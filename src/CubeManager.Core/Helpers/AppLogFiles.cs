using System.IO.Compression;
using System.Text;

namespace CubeManager.Core.Helpers;

/// <summary>
/// Serilog 로그 파일(%APPDATA%\CubeManager\logs\cube-YYYYMMDD.log) 조회·압축 공용 헬퍼.
/// 텔레그램 /로그 전송과 개발자용 암호화 업로드가 같이 쓴다.
/// </summary>
public static class AppLogFiles
{
    /// <summary>Serilog retainedFileCountLimit과 동일.</summary>
    public const int MaxRetained = 7;

    public static string Directory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "CubeManager", "logs");

    /// <summary>최신순 로그 파일 최대 count개. 폴더가 없으면 빈 목록.</summary>
    public static IReadOnlyList<FileInfo> GetRecent(int count)
    {
        if (!System.IO.Directory.Exists(Directory)) return Array.Empty<FileInfo>();

        return new DirectoryInfo(Directory).GetFiles("cube-*.log")
            .OrderByDescending(f => f.Name, StringComparer.Ordinal)
            .Take(count)
            .ToList();
    }

    /// <summary>Serilog가 쓰는 중인 파일도 읽을 수 있게 공유 모드로 연다.</summary>
    public static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>로그 파일들(+ 선택적 텍스트 항목)을 zip으로 묶어 메모리 스트림으로 반환 (Position=0).</summary>
    public static async Task<MemoryStream> CreateZipAsync(
        IEnumerable<FileInfo> files,
        IReadOnlyDictionary<string, string>? extraTextEntries = null,
        CancellationToken ct = default)
    {
        var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in files)
            {
                var entry = archive.CreateEntry(file.Name, CompressionLevel.Optimal);
                await using var entryStream = entry.Open();
                await using var source = OpenShared(file.FullName);
                await source.CopyToAsync(entryStream, ct);
            }

            foreach (var (name, text) in extraTextEntries ?? new Dictionary<string, string>())
            {
                var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
                await using var entryStream = entry.Open();
                var bytes = Encoding.UTF8.GetBytes(text);
                await entryStream.WriteAsync(bytes, ct);
            }
        }
        zip.Position = 0;
        return zip;
    }
}
