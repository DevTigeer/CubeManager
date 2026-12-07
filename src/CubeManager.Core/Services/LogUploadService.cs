using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using CubeManager.Core.Helpers;
using CubeManager.Core.Interfaces.Services;
using Serilog;

namespace CubeManager.Core.Services;

/// <summary>
/// 로그를 암호화해 비공개 저장소(DevTigeer/cubemanager-logs)의 logs/ 에 올린다.
///
/// 보안: 업로드 토큰은 공개 설치파일에 포함되므로 누구나 꺼낼 수 있다고 가정한다.
/// 그래서 로그는 공개키로만 암호화해 올리고, 개인키는 개발자 맥에만 둔다
/// → 토큰이 유출돼도 로그 내용은 읽을 수 없다. (토큰 권한: 이 저장소 Contents 읽기/쓰기만)
///
/// 파일 형식 (.cmlog):
///   "CML1"(4) | RSA-OAEP-SHA256으로 감싼 AES 키(384, RSA-3072) | IV(16) | AES-256-CBC(PKCS7) 암호문(zip)
/// 복호화: CubeManager 저장소 tools/fetch-store-logs.sh (openssl).
/// </summary>
public class LogUploadService : ILogUploadService
{
    private const string Repo = "DevTigeer/cubemanager-logs";
    private static readonly byte[] Magic = "CML1"u8.ToArray();

    // 개발자 맥 ~/.config/cubemanager-logkey/private.pem 의 공개키. 교체 시 개인키와 함께 바꿀 것.
    private const string PublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEAkkSkFHTjv7AnYLK85Lb1
        nltvilMFHGcVAPQzttMa+YDqJ/6kSdP/2f+H8aundakqTTkC4R6lNAHCC///CWv5
        gB1NyHPulTQjBNVUiYfgasXuT8Dz5+4SIZSdLYr9b8BXd6nPxikHZ9z+cAqJ0hDl
        OcLEHIMMq6AqvA2RVJfdGSZ6x87VDfhK18kvU/SGffAqT9ghww/B0t4XpCSHe7Bz
        cBdkm91aJSa0e0bKMQK2mC1RvLEMtZ20HSfs9G0I3gxjqQkCXnBFyAvHgYSB8qeK
        Op7wVgwd3sl/b8xSac0FvcI3NFya2v6jHW1jpuMA3rnuh3JJvGJ2HCrptDgmr/c5
        qBA+F+Z2wArL5AEVNXp1BlSFJnYH2WlaCxA00HREw9iVj3h0/WR1x8CVENxdwhvW
        gwiKecSp1CfWop+8ZLakElS5A5VI4Sx1h4DWu3axrbJ7v9avMRKD5FcAqv5F+rRU
        zoTt5/RIcdppmMvIRTdurpkx1Zpzjhs/OyroyEak3N5HAgMBAAE=
        -----END PUBLIC KEY-----
        """;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    private readonly string? _token;

    /// <param name="token">빌드 시 주입된 GitHub fine-grained 토큰. 없으면 업로드 비활성.</param>
    public LogUploadService(string? token)
    {
        _token = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
    }

    public bool IsConfigured => _token != null;

    public async Task<LogUploadResult> UploadAsync(string infoText, CancellationToken cancellationToken = default)
    {
        if (_token == null)
            return LogUploadResult.Fail("업로드 설정이 없는 빌드입니다.");

        try
        {
            var files = AppLogFiles.GetRecent(AppLogFiles.MaxRetained);
            using var zip = await AppLogFiles.CreateZipAsync(
                files,
                new Dictionary<string, string> { ["info.txt"] = infoText },
                cancellationToken);

            var encrypted = Encrypt(zip.ToArray());
            var path = $"logs/{DateTime.Now:yyyyMMdd-HHmmss}-{SafeMachineName()}.cmlog";

            using var request = new HttpRequestMessage(HttpMethod.Put,
                $"https://api.github.com/repos/{Repo}/contents/{path}")
            {
                Content = JsonContent.Create(new
                {
                    message = $"log upload {path}",
                    content = Convert.ToBase64String(encrypted)
                })
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            request.Headers.UserAgent.ParseAdd("CubeManager-LogUpload");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

            using var response = await Http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                Log.Warning("로그 업로드 실패: {Status} {Body}", (int)response.StatusCode,
                    body.Length > 300 ? body[..300] : body);
                return LogUploadResult.Fail($"업로드 실패 (HTTP {(int)response.StatusCode})");
            }

            Log.Information("로그 업로드 완료: {Path} (로그 {Count}개, {Size}KB)",
                path, files.Count, encrypted.Length / 1024);
            return LogUploadResult.Ok(Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "로그 업로드 실패");
            return LogUploadResult.Fail($"업로드 실패: {ex.Message}");
        }
    }

    private static byte[] Encrypt(byte[] plain)
    {
        using var aes = Aes.Create();
        aes.KeySize = 256;
        aes.GenerateKey();
        aes.GenerateIV();
        var cipher = aes.EncryptCbc(plain, aes.IV, PaddingMode.PKCS7);

        using var rsa = RSA.Create();
        rsa.ImportFromPem(PublicKeyPem);
        var wrappedKey = rsa.Encrypt(aes.Key, RSAEncryptionPadding.OaepSHA256);

        using var output = new MemoryStream(Magic.Length + wrappedKey.Length + aes.IV.Length + cipher.Length);
        output.Write(Magic);
        output.Write(wrappedKey);
        output.Write(aes.IV);
        output.Write(cipher);
        return output.ToArray();
    }

    private static string SafeMachineName()
    {
        var sb = new StringBuilder();
        foreach (var c in Environment.MachineName)
            sb.Append(char.IsAsciiLetterOrDigit(c) || c == '-' ? c : '_');
        return sb.Length == 0 ? "pc" : sb.ToString();
    }
}
