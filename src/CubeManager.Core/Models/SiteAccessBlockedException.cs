namespace CubeManager.Core.Models;

/// <summary>
/// 예약 사이트가 403(Forbidden)으로 접속을 거부했을 때 발생.
/// 대부분 사이트(호스팅) 방화벽이 현재 네트워크의 공인 IP를 차단한 경우라
/// 재시도할수록 차단이 길어진다 → 호출 측은 재시도하지 말고 BlockedUntil까지 대기.
/// </summary>
public sealed class SiteAccessBlockedException : Exception
{
    public DateTime BlockedUntil { get; }

    public SiteAccessBlockedException(DateTime blockedUntil)
        : base($"예약 사이트가 이 네트워크의 접속을 차단했습니다(403). " +
               $"자동 조회를 {blockedUntil:HH:mm}까지 멈춥니다.")
    {
        BlockedUntil = blockedUntil;
    }
}
