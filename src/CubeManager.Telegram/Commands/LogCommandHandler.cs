using System.Reflection;
using System.Text;
using CubeManager.Core.Helpers;
using CubeManager.Core.Interfaces.Services;
using Telegram.Bot;
using Telegram.Bot.Types;

namespace CubeManager.Telegram.Commands;

/// <summary>
/// 매장 PC의 앱 로그를 원격으로 받는다.
///   1) 예약 사이트 접속 진단 (공인 IP, 응답 코드)
///   2) 보관 중인 로그 전체를 암호화해 개발자 저장소로 업로드 → 개발자가 직접 내려받아 확인
///   3) 채팅방에도 로그 파일 전송: /로그 = 오늘, /로그 N = 최근 N개 zip
/// </summary>
public sealed class LogCommandHandler : ICommandHandler
{
    private readonly ILogUploadService _upload;
    private readonly IReservationScraperService _scraper;

    public LogCommandHandler(ILogUploadService upload, IReservationScraperService scraper)
    {
        _upload = upload;
        _scraper = scraper;
    }

    public string Command => "log";
    public IReadOnlyList<string> Aliases => new[] { "로그", "에러로그" };
    public string Description =>
        $"로그를 개발자에게 업로드 + 파일 받기 (인자 없음=오늘, /로그 3 = 최근 3일 zip, 최대 {AppLogFiles.MaxRetained})";

    public async Task HandleAsync(CommandContext ctx)
    {
        var ct = ctx.CancellationToken;

        var count = 1;
        if (ctx.Args.Length > 0 &&
            (!int.TryParse(ctx.Args[0], out count) || count < 1 || count > AppLogFiles.MaxRetained))
        {
            await ctx.Client.SendMessage(ctx.ChatId,
                $"사용법: /로그 또는 /로그 N (N = 1~{AppLogFiles.MaxRetained})", cancellationToken: ct);
            return;
        }

        await ctx.Client.SendMessage(ctx.ChatId, "⏳ 로그 정리 중...", cancellationToken: ct);

        // 1) 접속 진단 → 2) 개발자 업로드 (채팅 전송이 실패해도 업로드는 먼저 끝나도록)
        var diag = await _scraper.DiagnoseSiteAccessAsync();
        var info = new StringBuilder()
            .AppendLine($"앱 버전: {AppVersion()}")
            .AppendLine($"PC: {Environment.MachineName}")
            .AppendLine($"시각: {DateTime.Now:yyyy-MM-dd HH:mm:ss}")
            .AppendLine(diag)
            .ToString();

        var uploadLine = _upload.IsConfigured
            ? await UploadLineAsync(info, ct)
            : "🔐 개발자 업로드: 이 버전에는 업로드 설정이 없습니다.";

        await ctx.Client.SendMessage(ctx.ChatId, $"{uploadLine}\n\n📡 접속 진단\n{diag}", cancellationToken: ct);

        // 3) 채팅방으로 로그 파일 전송
        var files = AppLogFiles.GetRecent(count);
        if (files.Count == 0)
        {
            await ctx.Client.SendMessage(ctx.ChatId, "로그 파일이 없습니다.", cancellationToken: ct);
            return;
        }

        if (count == 1)
        {
            var file = files[0];
            using var content = new MemoryStream();
            await using (var source = AppLogFiles.OpenShared(file.FullName))
                await source.CopyToAsync(content, ct); // 업로드 중 길이가 바뀌지 않도록 복사본 전송
            content.Position = 0;

            await ctx.Client.SendDocument(ctx.ChatId,
                InputFile.FromStream(content, file.Name),
                caption: $"📄 {file.Name} ({Math.Max(1, content.Length / 1024):N0}KB)",
                cancellationToken: ct);
            return;
        }

        using var zip = await AppLogFiles.CreateZipAsync(files, ct: ct);
        await ctx.Client.SendDocument(ctx.ChatId,
            InputFile.FromStream(zip, $"cube-logs-{DateTime.Now:yyyyMMdd-HHmm}.zip"),
            caption: $"🗂 로그 {files.Count}개: {string.Join(", ", files.Select(f => f.Name))}",
            cancellationToken: ct);
    }

    private async Task<string> UploadLineAsync(string info, CancellationToken ct)
    {
        var result = await _upload.UploadAsync(info, ct);
        return result.Success
            ? $"🔐 개발자 업로드 완료 ({result.Message})"
            : $"⚠️ 개발자 업로드 {result.Message}";
    }

    private static string AppVersion()
    {
        var asm = Assembly.GetEntryAssembly();
        var info = asm?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return info?.Split('+')[0] ?? asm?.GetName().Version?.ToString() ?? "알 수 없음";
    }
}
