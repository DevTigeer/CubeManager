using System.Net;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using AngleSharp;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using CubeManager.Core.Helpers;
using CubeManager.Core.Interfaces.Repositories;
using CubeManager.Core.Interfaces.Services;
using CubeManager.Core.Models;
using Serilog;

namespace CubeManager.Core.Services;

/// <summary>
/// 예약 사이트 조회. 사이트 방화벽에 차단된 적이 있어(2026-12) 요청을 최소로 유지한다.
///   - 평소: 주기당 GET 1회. 로그인은 세션이 없거나 끊겼을 때만, 한 번의 조회에서 최대 1회.
///   - 사이트가 거부(403/429)하거나 로그인이 안 되면 재시도하지 않고 자동 조회를 쉰다.
///   - 오류(5xx·네트워크)에는 즉시 재시도·재로그인하지 않는다. 다음 주기에 다시 본다.
/// </summary>
[SupportedOSPlatform("windows")]
public class ReservationScraperService : IReservationScraperService
{
    // 헤더 없는 요청은 호스팅 방화벽이 봇으로 분류한다 → 일반 크롬 브라우저처럼 보낸다.
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    // 자동 조회 휴식: 30분 → 60분 → 120분(최대). 조회 성공 시 초기화.
    private const int PauseBaseMinutes = 30;
    private const int PauseMaxMinutes = 120;

    // 사이트가 거부한 직후에는 수동 조회·연결 테스트를 연타해도 요청을 보내지 않는다.
    private static readonly TimeSpan RetryGapAfterRefusal = TimeSpan.FromSeconds(60);

    private readonly IConfigRepository _configRepo;
    private readonly SemaphoreSlim _gate = new(1, 1); // 자동·수동 조회가 겹쳐 로그인이 중복되지 않게 직렬화
    private HttpClient? _httpClient;
    private CookieContainer? _cookieContainer;

    private DateTime? _pausedUntil;
    private DateTime _pausedAt;
    private bool _pausedByRefusal;
    private string _pauseMessage = "";
    private int _consecutivePauses;

    public ReservationScraperService(IConfigRepository configRepo)
    {
        _configRepo = configRepo;
    }

    public DateTime? AutoFetchBlockedUntil =>
        _pausedUntil is { } until && until > DateTime.Now ? until : null;

    public string? AutoFetchBlockedReason => AutoFetchBlockedUntil is null ? null : _pauseMessage;

    public async Task<IEnumerable<Reservation>> FetchReservationsAsync(DateTime date)
    {
        var (id, pw) = await GetCredentialsAsync();
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(pw))
            throw new InvalidOperationException("웹 자격증명이 설정되지 않았습니다. 설정 탭에서 입력하세요.");

        var baseUrl = await _configRepo.GetAsync("web_base_url")
                      ?? "http://www.cubeescape.co.kr";

        var dateStr = date.ToString("yy-MM-dd");
        var url = $"{baseUrl}/adm/room_list.php?sfl=r_date&stx={dateStr}";
        Log.Information("예약 조회: {Url}", url);

        var html = await FetchListHtmlAsync(id, pw, baseUrl, url);

        var config = Configuration.Default;
        var context = BrowsingContext.New(config);
        var page = await context.OpenAsync(req => req.Content(html));

        var results = ParseReservations(page, date);
        Log.Information("예약 조회 완료: {Count}건", results.Count);
        return results;
    }

    /// <summary>예약 목록 HTML을 가져온다. 한 번에 하나씩만 실행되고, 성공하면 휴식 상태를 푼다.</summary>
    private async Task<string> FetchListHtmlAsync(string id, string pw, string baseUrl, string url)
    {
        await _gate.WaitAsync();
        try
        {
            ThrowIfRefusedRecently();
            var html = await FetchListHtmlCoreAsync(id, pw, baseUrl, url);
            ResetPauseState();
            return html;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string> FetchListHtmlCoreAsync(string id, string pw, string baseUrl, string url)
    {
        // 1) 세션(클라이언트)이 없으면 로그인
        var loggedInNow = false;
        if (_httpClient == null)
        {
            await LoginAsync(id, pw, baseUrl);
            loggedInNow = true;
        }

        // 2) 예약 조회. 예약 목록 표가 있으면 로그인된 정상 응답이다 (평소에는 여기서 끝: GET 1회).
        //    관리자 화면은 로그인 상태에서도 "로그인" 문구를 포함해, 문구로 판정하면 매 주기 재로그인한다.
        var html = await GetHtmlAsync(url);
        if (IsReservationListPage(html)) return html;

        // 3) 목록이 없다 = 세션 만료. 이번 조회에서 아직 로그인하지 않았을 때만 1회 재로그인.
        if (!loggedInNow)
        {
            Log.Information("세션 만료(예약 목록 없음) — 재로그인 | {Page}", DescribePage(html));
            DisposeClient();
            await LoginAsync(id, pw, baseUrl);
            html = await GetHtmlAsync(url);
            if (IsReservationListPage(html)) return html;
        }

        // 4) 방금 로그인했는데도 목록이 없다 = 로그인 실패(비밀번호 변경 등).
        //    그대로 두면 2분마다 실패한 로그인을 반복해 비밀번호 대입 공격처럼 보인다 → 자동 조회를 쉰다.
        //    빈 목록으로 넘기지 않으므로 그날 예약이 "삭제"로 잘못 바뀌는 일도 없다.
        throw Pause(
            refusal: false,
            "예약 사이트 로그인에 실패했습니다. 설정 탭에서 아이디/비밀번호를 확인하세요.",
            DescribePage(html));
    }

    /// <summary>
    /// 로그인된 예약 목록 페이지인지. 로그인된 목록 페이지에는 예약 0건인 날도 표가 있고,
    /// 로그인 안 된 응답("오류안내 페이지 — 로그인 하십시오")에는 표가 없다 (2026-12-21 실제 응답 확인).
    /// </summary>
    private static bool IsReservationListPage(string html) =>
        html.Contains("<table", StringComparison.OrdinalIgnoreCase);

    /// <summary>판정 근거를 로그로 남기기 위한 요약 (본문 내용은 남기지 않는다).</summary>
    private static string DescribePage(string html)
    {
        var title = Regex.Match(html, @"<title>\s*(.*?)\s*</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return $"길이={html.Length}, 제목='{(title.Success ? title.Groups[1].Value : "")}', " +
               $"표={IsReservationListPage(html)}, 예약번호={html.Contains("예약번호")}, " +
               $"login_check={html.Contains("login_check")}, mb_password={html.Contains("mb_password")}, " +
               $"로그인문구={html.Contains("로그인")}";
    }

    public async Task<bool> TestConnectionAsync(string id, string password)
    {
        await _gate.WaitAsync();
        try
        {
            if (IsRefusedRecently())
            {
                Log.Information("연결 테스트 생략 — 사이트가 방금 접속을 거부함 ({Until:HH:mm}까지 휴식)", _pausedUntil);
                return false;
            }

            var baseUrl = await _configRepo.GetAsync("web_base_url")
                          ?? "http://www.cubeescape.co.kr";

            // HttpClient + CookieContainer로 직접 POST 로그인
            using var client = CreateClient(new CookieContainer(), TimeSpan.FromSeconds(15));

            var loginData = new FormUrlEncodedContent([
                new KeyValuePair<string, string>("mb_id", id),
                new KeyValuePair<string, string>("mb_password", password),
                new KeyValuePair<string, string>("url", $"{baseUrl}/adm")
            ]);

            var loginUrl = $"{baseUrl}/bbs/login_check.php";
            using var loginResult = await client.PostAsync(loginUrl, loginData);
            Log.Information("로그인 POST 응답: {StatusCode}", loginResult.StatusCode);

            // 사이트가 거부하면 두 번째 요청을 보내지 않는다
            if (IsRefusal(loginResult.StatusCode))
            {
                Pause(refusal: true, RefusalMessage(loginResult.StatusCode),
                    $"{loginUrl} | 본문: {await ReadSnippetAsync(loginResult)}");
                return false;
            }

            // 로그인 성공 판별: 관리자 페이지 접근 가능 여부
            var testResponse = await client.GetStringAsync($"{baseUrl}/adm/");

            // 관리자 페이지에 "예약" 또는 "관리"가 있으면 성공
            var success = testResponse.Contains("예약") || testResponse.Contains("관리");
            Log.Information("연결 테스트 결과: {Result}, 본문길이: {Len}",
                success ? "성공" : "실패", testResponse.Length);

            return success;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "연결 테스트 실패");
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> DiagnoseSiteAccessAsync()
    {
        var baseUrl = await _configRepo.GetAsync("web_base_url") ?? "http://www.cubeescape.co.kr";

        // 사이트에는 앱과 같은 방식의 GET 1회만 보낸다.
        // (브라우저 정보 없는 요청은 사이트 봇 차단 규칙에 걸리므로 보내지 않는다.)
        using var browserLike = CreateClient(new CookieContainer(), TimeSpan.FromSeconds(10));
        using var plain = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        var lines = new List<string>
        {
            $"공인 IP: {await ProbeAsync(plain, "https://api.ipify.org", readBody: true)}",
            $"예약 사이트(앱 방식): {await ProbeAsync(browserLike, $"{baseUrl}/")}",
            $"자동 조회 휴식: {(AutoFetchBlockedUntil is { } until ? $"{until:HH:mm}까지 — {_pauseMessage}" : "없음")}"
        };
        var text = string.Join("\n", lines);
        Log.Information("[SCRAPER] 접속 진단\n{Diag}", text);
        return text;
    }

    private static async Task<string> ProbeAsync(HttpClient client, string url, bool readBody = false)
    {
        try
        {
            using var response = await client.GetAsync(url);
            if (readBody && response.IsSuccessStatusCode)
                return (await response.Content.ReadAsStringAsync()).Trim();
            return $"{(int)response.StatusCode} {response.StatusCode}";
        }
        catch (Exception ex)
        {
            return $"실패 ({ex.GetType().Name}: {ex.Message})";
        }
    }

    private async Task<(string id, string pw)> GetCredentialsAsync()
    {
        var encId = await _configRepo.GetAsync("web_login_id") ?? "";
        var encPw = await _configRepo.GetAsync("web_login_pw") ?? "";

        return (CredentialHelper.Decrypt(encId), CredentialHelper.Decrypt(encPw));
    }

    /// <summary>새로 로그인</summary>
    private async Task LoginAsync(string id, string pw, string baseUrl)
    {
        _cookieContainer = new CookieContainer();
        _httpClient = CreateClient(_cookieContainer, TimeSpan.FromSeconds(30));

        var loginData = new FormUrlEncodedContent([
            new KeyValuePair<string, string>("mb_id", id),
            new KeyValuePair<string, string>("mb_password", pw),
            new KeyValuePair<string, string>("url", $"{baseUrl}/adm")
        ]);

        var loginUrl = $"{baseUrl}/bbs/login_check.php";
        using var response = await _httpClient.PostAsync(loginUrl, loginData);
        await ThrowIfRefusedAsync(response, loginUrl);
        Log.Information("웹 로그인 완료 (응답 {Status})", (int)response.StatusCode);
    }

    /// <summary>
    /// GET 후 상태 확인. 거부(403/429)는 휴식 처리, 그 외 실패는 URL·코드를 남기고 HttpRequestException.
    /// 실패해도 여기서 재시도·재로그인하지 않는다 (서버가 힘들 때 요청을 더 보내지 않기 위함).
    /// </summary>
    private async Task<string> GetHtmlAsync(string url)
    {
        using var response = await _httpClient!.GetAsync(url);
        await ThrowIfRefusedAsync(response, url);

        if (!response.IsSuccessStatusCode)
            Log.Warning("예약 사이트 응답 오류: {Status} {Url}", (int)response.StatusCode, url);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadAsStringAsync();
    }

    private static bool IsRefusal(HttpStatusCode status) =>
        status is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests;

    private static string RefusalMessage(HttpStatusCode status) =>
        $"예약 사이트가 이 네트워크의 접속을 차단했습니다({(int)status}).";

    /// <summary>
    /// 사이트가 거부(403 차단 / 429 요청 과다)하면 재시도하지 않고 자동 조회를 쉰다.
    /// 거부된 상태에서 계속 요청하면 방화벽 차단이 연장된다.
    /// </summary>
    private async Task ThrowIfRefusedAsync(HttpResponseMessage response, string url)
    {
        if (!IsRefusal(response.StatusCode)) return;

        throw Pause(refusal: true, RefusalMessage(response.StatusCode),
            $"{url} | Server={response.Headers.Server} | 본문: {await ReadSnippetAsync(response)}");
    }

    /// <summary>자동 조회 휴식 시작. 세션을 버리고, 호출 측이 던질 예외를 만들어 돌려준다.</summary>
    private SiteAccessBlockedException Pause(bool refusal, string userMessage, string logDetail)
    {
        _consecutivePauses++;
        var minutes = Math.Min(PauseBaseMinutes << Math.Min(_consecutivePauses - 1, 3), PauseMaxMinutes);
        var until = DateTime.Now.AddMinutes(minutes);

        _pausedUntil = until;
        _pausedAt = DateTime.Now;
        _pausedByRefusal = refusal;
        _pauseMessage = $"{userMessage} 자동 조회를 {until:HH:mm}까지 멈춥니다.";

        Log.Warning("[SCRAPER] {Message} | 연속 {Count}회 | {Detail}", _pauseMessage, _consecutivePauses, logDetail);

        DisposeClient(); // 다음 시도 때 새로 로그인
        return new SiteAccessBlockedException(until, _pauseMessage);
    }

    private bool IsRefusedRecently() =>
        _pausedByRefusal && AutoFetchBlockedUntil is not null
        && DateTime.Now - _pausedAt < RetryGapAfterRefusal;

    /// <summary>거부 직후(1분 이내)의 수동 재시도는 사이트에 보내지 않는다. 로그인 실패 휴식에는 적용하지 않는다(비밀번호를 고친 뒤 바로 확인할 수 있게).</summary>
    private void ThrowIfRefusedRecently()
    {
        if (!IsRefusedRecently()) return;

        throw new SiteAccessBlockedException(_pausedUntil!.Value,
            $"{_pauseMessage} (방금 확인했습니다. 1분 뒤에 다시 눌러 주세요.)");
    }

    private void ResetPauseState()
    {
        if (_consecutivePauses > 0)
            Log.Information("[SCRAPER] 예약 사이트 조회 회복 (직전 연속 휴식 {Count}회)", _consecutivePauses);
        _consecutivePauses = 0;
        _pausedUntil = null;
        _pausedByRefusal = false;
        _pauseMessage = "";
    }

    private static async Task<string> ReadSnippetAsync(HttpResponseMessage response)
    {
        try
        {
            var text = Regex.Replace(await response.Content.ReadAsStringAsync(), @"\s+", " ").Trim();
            return text.Length > 300 ? text[..300] : text;
        }
        catch
        {
            return "";
        }
    }

    private static HttpClient CreateClient(CookieContainer cookies, TimeSpan timeout)
    {
        var handler = new HttpClientHandler { CookieContainer = cookies };
        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept",
            "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "ko-KR,ko;q=0.9,en;q=0.8");
        return client;
    }

    /// <summary>기존 HttpClient 정리</summary>
    private void DisposeClient()
    {
        _httpClient?.Dispose();
        _httpClient = null;
    }

    /// <summary>
    /// 실제 cubeescape.co.kr/adm/room_list.php HTML 구조:
    /// <table>
    ///   <thead> 체크 | 지점명 | 예약번호 | 예약일 | 시간 | 선택테마 | 인원 | 예약자 | 연락처 | IP | 등록일 | 관리 </thead>
    ///   <tbody>
    ///     <tr> 한 행 = 한 예약건 </tr>
    ///   </tbody>
    /// </table>
    /// </summary>
    private static List<Reservation> ParseReservations(IDocument page, DateTime date)
    {
        var reservations = new List<Reservation>();

        var table = page.QuerySelector("table");
        if (table == null)
        {
            Log.Warning("예약 테이블을 찾을 수 없음");
            return reservations;
        }

        // 헤더 인덱스 매핑 (유연하게 처리)
        var headers = table.QuerySelectorAll("thead th")
            .Select((h, i) => (text: h.TextContent.Trim(), index: i))
            .ToList();

        int ColIndex(string keyword)
        {
            var header = headers.FirstOrDefault(h => h.text.Contains(keyword));
            return string.IsNullOrWhiteSpace(header.text) ? -1 : header.index;
        }

        var idxTime = ColIndex("시간");
        var idxTheme = ColIndex("테마");
        var idxCount = ColIndex("인원");
        var idxName = ColIndex("예약자");
        var idxPhone = ColIndex("연락처");
        var idxReservationNo = ColIndex("예약번호");

        var rows = table.QuerySelectorAll("tbody tr");

        foreach (var row in rows)
        {
            var cells = row.QuerySelectorAll("td").ToList();
            if (cells.Count < 6) continue;

            var timeText = SafeCell(cells, idxTime);
            var themeText = SafeCell(cells, idxTheme);
            var countText = SafeCell(cells, idxCount);
            var nameText = SafeCell(cells, idxName);
            var phoneText = SafeCell(cells, idxPhone);
            var reservationNo = NormalizeReservationId(SafeCell(cells, idxReservationNo));
            if (string.IsNullOrWhiteSpace(reservationNo))
                reservationNo = NormalizeReservationId(row.QuerySelector("input[name='r_num']")?.GetAttribute("value") ?? "");

            // 인원 파싱: "2 명" → 2
            var countMatch = Regex.Match(countText, @"(\d+)");
            var headcount = countMatch.Success ? int.Parse(countMatch.Groups[1].Value) : 0;

            // 전화번호 정규화
            var phoneMatch = Regex.Match(phoneText, @"(01[016789]-?\d{3,4}-?\d{4})");

            reservations.Add(new Reservation
            {
                WebReservationId = reservationNo,
                ReservationDate = date.ToString("yyyy-MM-dd"),
                TimeSlot = timeText,
                ThemeName = themeText,
                CustomerName = nameText,
                Headcount = headcount,
                CustomerPhone = phoneMatch.Success ? phoneMatch.Groups[1].Value : null,
                Status = "confirmed",
                RawHtml = row.OuterHtml,
                SyncedAt = DateTime.Now
            });
        }

        Log.Information("예약 파싱 완료: {Count}건", reservations.Count);
        return reservations;
    }

    private static string SafeCell(List<AngleSharp.Dom.IElement> cells, int index) =>
        index >= 0 && index < cells.Count ? cells[index].TextContent.Trim() : "";

    private static string? NormalizeReservationId(string value)
    {
        var normalized = Regex.Replace(value, @"\D", "");
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }
}
