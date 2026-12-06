using System.IO.Compression;
using Telegram.Bot;
using Telegram.Bot.Types;

namespace CubeManager.Telegram.Commands;

/// <summary>
/// 매장 PC의 앱 로그(%APPDATA%\CubeManager\logs)를 파일로 받는다.
/// 매장 PC에 직접 접근하지 않고 원격으로 오류 원인을 확인하기 위함.
///   /로그     → 가장 최근(오늘) 로그 파일
///   /로그 N   → 최근 N개(1~7) 로그를 zip으로
/// </summary>
public sealed class LogCommandHandler : ICommandHandler
{
    private const int MaxFiles = 7; // Serilog retainedFileCountLimit과 동일

    public string Command => "log";
    public IReadOnlyList<string> Aliases => new[] { "로그", "에러로그" };
    public string Description => $"앱 로그 파일 받기 (인자 없음=오늘, /로그 3 = 최근 3일 zip, 최대 {MaxFiles})";

    public async Task HandleAsync(CommandContext ctx)
    {
        var ct = ctx.CancellationToken;

        var count = 1;
        if (ctx.Args.Length > 0 &&
            (!int.TryParse(ctx.Args[0], out count) || count < 1 || count > MaxFiles))
        {
            await ctx.Client.SendMessage(ctx.ChatId,
                $"사용법: /로그 또는 /로그 N (N = 1~{MaxFiles})", cancellationToken: ct);
            return;
        }

        var logDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "CubeManager", "logs");

        var files = Directory.Exists(logDir)
            ? new DirectoryInfo(logDir).GetFiles("cube-*.log")
                .OrderByDescending(f => f.Name, StringComparer.Ordinal)
                .Take(count)
                .ToList()
            : new List<FileInfo>();

        if (files.Count == 0)
        {
            await ctx.Client.SendMessage(ctx.ChatId, "로그 파일이 없습니다.", cancellationToken: ct);
            return;
        }

        if (count == 1)
        {
            var file = files[0];
            using var content = await ReadSharedAsync(file.FullName, ct);
            await ctx.Client.SendDocument(ctx.ChatId,
                InputFile.FromStream(content, file.Name),
                caption: $"📄 {file.Name} ({Math.Max(1, content.Length / 1024):N0}KB)",
                cancellationToken: ct);
            return;
        }

        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in files)
            {
                var entry = archive.CreateEntry(file.Name, CompressionLevel.Optimal);
                await using var entryStream = entry.Open();
                await using var source = OpenShared(file.FullName);
                await source.CopyToAsync(entryStream, ct);
            }
        }
        zip.Position = 0;

        await ctx.Client.SendDocument(ctx.ChatId,
            InputFile.FromStream(zip, $"cube-logs-{DateTime.Now:yyyyMMdd-HHmm}.zip"),
            caption: $"🗂 로그 {files.Count}개: {string.Join(", ", files.Select(f => f.Name))}",
            cancellationToken: ct);
    }

    /// <summary>Serilog가 쓰는 중인 파일도 읽을 수 있게 공유 모드로 연다.</summary>
    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>업로드 중 파일 길이가 바뀌지 않도록 메모리로 복사해서 보낸다.</summary>
    private static async Task<MemoryStream> ReadSharedAsync(string path, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        await using (var source = OpenShared(path))
            await source.CopyToAsync(buffer, ct);
        buffer.Position = 0;
        return buffer;
    }
}
