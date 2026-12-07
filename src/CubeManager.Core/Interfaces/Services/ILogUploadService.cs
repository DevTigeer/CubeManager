namespace CubeManager.Core.Interfaces.Services;

/// <summary>
/// 매장 PC 로그를 암호화해 개발자 전용 비공개 GitHub 저장소에 올린다.
/// 개발자는 매장 PC에 접근하지 않고 로그를 받아 볼 수 있다.
/// </summary>
public interface ILogUploadService
{
    /// <summary>업로드 토큰이 빌드에 포함됐는지. false면 업로드 불가.</summary>
    bool IsConfigured { get; }

    /// <summary>보관 중인 로그 전체 + info.txt를 zip → 암호화 → 업로드.</summary>
    Task<LogUploadResult> UploadAsync(string infoText, CancellationToken cancellationToken = default);
}

public record LogUploadResult(bool Success, string Message)
{
    public static LogUploadResult Ok(string message) => new(true, message);
    public static LogUploadResult Fail(string message) => new(false, message);
}
