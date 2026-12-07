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

[SupportedOSPlatform("windows")]
public class ReservationScraperService : IReservationScraperService
{
    // 헤더 없는 요청은 호스팅 방화벽이 봇으로 분류하기 쉽다 → 일반 크롬 브라우저처럼 보낸다.
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    // 403 차단 시 자동 조회 휴식: 30분 → 60분 → 120분(최대). 조회 성공 시 초기화.
    private const int BlockCooldownBaseMinutes = 30;
    private const int BlockCooldownMaxMinutes = 120;

    private readonly IConfigRepository _configRepo;
    private HttpClient? _httpClient;
    private CookieContainer? _cookieContainer;
    private DateTime? _blockedUntil;
    private int _consecutiveBlocks;

    public ReservationScraperService(IConfigRepository configRepo)
    {
        _configRepo = configRepo;
    }

    public DateTime? AutoFetchBlockedUntil =>
        _blockedUntil is { } until && until > DateTime.Now ? until : null;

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

        ResetBlockState();

        var config = Configuration.Default;
        var context = BrowsingContext.New(config);
        var page = await context.OpenAsync(req => req.Content(html));

        var results = ParseReservations(page, date);
        Log.Information("예약 조회 완료: {Count}건", results.Count);
        return results;
    }

    /// <summary>
    /// 예약 목록 HTML을 가져온다. 로그인은 세션이 없거나 실제로 끊겼을 때만 한다.
    /// 평소에는 주기당 GET 1회 (브라우저로 페이지를 새로고침하는 것과 같은 수준).
    /// </summary>
    private async Task<string> FetchListHtmlAsync(string id, string pw, string baseUrl, string url)
    {
        // 1) 세션(클라이언트)이 없으면 로그인
        if (_httpClient == null)
            await LoginAsync(id, pw, baseUrl);

        // 2) 예약 조회
        string html;
        try
        {
            html = await GetHtmlAsync(url);
        }
        catch (HttpRequestException ex)
        {
            // 네트워크 에러(403 제외 — 403은 SiteAccessBlockedException) → 재로그인 1회 시도
            Log.Warning(ex, "HTTP 요청 실패 — 재로그인 시도");
            DisposeClient();
            await LoginAsync(id, pw, baseUrl);
            html = await GetHtmlAsync(url);
        }

        // 3) 세션 만료 판정: 예약 목록 표가 있으면 로그인된 정상 응답이다.
        //    관리자 화면은 로그인 상태에서도 "로그인" 문구를 포함해, 문구만으로 판정하면
        //    매 주기 재로그인하게 된다 (v0.3.34까지 하루 수백 회 로그인의 원인).
        if (!HasReservationList(html) && IsLoginPage(html))
        {
            Log.Information("세션 만료(로그인 페이지 응답) — 재로그인 | {Page}", DescribePage(html));
            DisposeClient();
            await LoginAsync(id, pw, baseUrl);
            html = await GetHtmlAsync(url);

            if (!HasReservationList(html))
                Log.Warning("재로그인 후에도 예약 목록이 없음 | {Page}", DescribePage(html));
        }

        return html;
    }

    /// <summary>예약 목록 표(헤더에 예약번호·예약자)가 있는 응답인지. 예약 0건인 날도 헤더는 있다.</summary>
    private static bool HasReservationList(string html) =>
        html.Contains("<table", StringComparison.OrdinalIgnoreCase)
        && html.Contains("예약번호") && html.Contains("예약자");

    /// <summary>판정 근거를 로그로 남기기 위한 요약 (본문 내용은 남기지 않는다).</summary>
    private static string DescribePage(string html)
    {
        var title = Regex.Match(html, @"<title>\s*(.*?)\s*</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return $"길이={html.Length}, 제목='{(title.Success ? title.Groups[1].Value : "")}', " +
               $"표={HasReservationList(html)}, login_check={html.Contains("login_check")}, " +
               $"mb_password={html.Contains("mb_password")}, 로그인문구={html.Contains("로그인")}";
    }

    public async Task<bool> TestConnectionAsync(string id, string password)
    {
        try
        {
            var baseUrl = await _configRepo.GetAsync("web_base_url")
                          ?? "http://www.cubeescape.co.kr";

            // HttpClient + CookieContainer로 직접 POST 로그인
            using var client = CreateClient(new CookieContainer(), TimeSpan.FromSeconds(15));

            var loginData = new FormUrlEncodedContent([
                new KeyValuePair<string, string>("mb_id", id),
                new KeyValuePair<string, string>("mb_password", password),
                new KeyValuePair<string, string>("url", $"{baseUrl}/adm")
            ]);

            var loginResult = await client.PostAsync($"{baseUrl}/bbs/login_check.php", loginData);
            Log.Information("로그인 POST 응답: {StatusCode}", loginResult.StatusCode);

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
    }

    public async Task<string> DiagnoseSiteAccessAsync()
    {
        var baseUrl = await _configRepo.GetAsync("web_base_url") ?? "http://www.cubeescape.co.kr";
        var home = $"{baseUrl}/";

        // 브라우저 방식이 403 → IP 차단 / 브라우저 방식 200 + UA 없음 403 → UA 필터만
        using var browserLike = CreateClient(new CookieContainer(), TimeSpan.FromSeconds(10));
        using var bare = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        var lines = new List<string>
        {
            $"공인 IP: {await ProbeAsync(bare, "https://api.ipify.org", readBody: true)}",
            $"예약 사이트(앱 방식): {await ProbeAsync(browserLike, home)}",
            $"예약 사이트(UA 없음): {await ProbeAsync(bare, home)}",
            $"자동 조회 휴식: {(AutoFetchBlockedUntil is { } until ? $"{until:HH:mm}까지" : "없음")}"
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

    /// <summary>응답 HTML이 로그인 페이지인지 판별</summary>
    private static bool IsLoginPage(string html) =>
        html.Contains("login_check") || html.Contains("mb_password") || html.Contains("로그인");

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
        await ThrowIfBlockedAsync(response, loginUrl);
        Log.Information("웹 로그인 완료 (응답 {Status})", (int)response.StatusCode);
    }

    /// <summary>GET 후 상태 확인. 403은 차단 처리, 그 외 실패는 URL·코드를 남기고 HttpRequestException.</summary>
    private async Task<string> GetHtmlAsync(string url)
    {
        using var response = await _httpClient!.GetAsync(url);
        await ThrowIfBlockedAsync(response, url);

        if (!response.IsSuccessStatusCode)
            Log.Warning("예약 사이트 응답 오류: {Status} {Url}", (int)response.StatusCode, url);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>
    /// 403이면 재시도하지 않고 자동 조회 휴식 시간을 정한 뒤 SiteAccessBlockedException.
    /// 차단 상태에서 계속 요청하면 방화벽 차단이 연장되므로 즉시 멈춘다.
    /// </summary>
    private async Task ThrowIfBlockedAsync(HttpResponseMessage response, string url)
    {
        if (response.StatusCode != HttpStatusCode.Forbidden) return;

        var body = await ReadSnippetAsync(response);
        _consecutiveBlocks++;
        var minutes = Math.Min(
            BlockCooldownBaseMinutes << Math.Min(_consecutiveBlocks - 1, 3),
            BlockCooldownMaxMinutes);
        var until = DateTime.Now.AddMinutes(minutes);
        _blockedUntil = until;

        Log.Warning(
            "[SCRAPER] 예약 사이트 403 차단 — {Url} | Server={Server} | 연속 {Count}회 | 자동 조회 {Until:HH:mm}까지 중지 | 본문: {Body}",
            url, response.Headers.Server?.ToString() ?? "", _consecutiveBlocks, until, body);

        DisposeClient(); // 차단된 세션은 버리고 다음 시도 때 새로 로그인
        throw new SiteAccessBlockedException(until);
    }

    private void ResetBlockState()
    {
        if (_consecutiveBlocks > 0)
            Log.Information("[SCRAPER] 예약 사이트 접속 회복 (직전 연속 차단 {Count}회)", _consecutiveBlocks);
        _consecutiveBlocks = 0;
        _blockedUntil = null;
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
