namespace CubeManager.Core.Models;

/// <summary>
/// 예약 사이트 자동 조회를 멈춰야 하는 상황에서 발생:
///   - 사이트가 접속을 거부(403 차단 / 429 요청 과다) — 대부분 방화벽이 이 네트워크의 공인 IP를 막은 경우
///   - 로그인 실패(비밀번호 변경 등)
/// 계속 시도하면 차단이 길어지거나 비밀번호 대입 공격처럼 보인다
/// → 호출 측은 재시도하지 말고 BlockedUntil까지 대기. Message는 사용자에게 그대로 보여 줄 수 있는 문장.
/// </summary>
public sealed class SiteAccessBlockedException : Exception
{
    public DateTime BlockedUntil { get; }

    public SiteAccessBlockedException(DateTime blockedUntil, string message) : base(message)
    {
        BlockedUntil = blockedUntil;
    }
}
