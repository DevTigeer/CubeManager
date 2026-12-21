using CubeManager.Core.Models;

namespace CubeManager.Core.Interfaces.Services;

public interface IReservationScraperService
{
    /// <summary>
    /// 지정 날짜의 예약 데이터를 웹에서 조회.
    /// 사이트가 거부(403/429)하거나 로그인에 실패하면 <see cref="SiteAccessBlockedException"/>을 던진다 (재시도 없음).
    /// </summary>
    Task<IEnumerable<Reservation>> FetchReservationsAsync(DateTime date);

    /// <summary>사이트 거부·로그인 실패 후 자동 조회를 쉬는 시각. 쉬는 중이 아니면 null.</summary>
    DateTime? AutoFetchBlockedUntil { get; }

    /// <summary>자동 조회를 쉬는 이유(사용자에게 보여 줄 문장). 쉬는 중이 아니면 null.</summary>
    string? AutoFetchBlockedReason { get; }

    /// <summary>
    /// 현재 네트워크에서 예약 사이트 접속 상태 진단 (공인 IP, 앱 방식 응답 코드, 자동 조회 휴식 여부).
    /// 사람이 읽는 여러 줄 텍스트. 예외를 던지지 않는다.
    /// </summary>
    Task<string> DiagnoseSiteAccessAsync();

    /// <summary>저장된 자격증명으로 연결 테스트 (로그인 시도)</summary>
    Task<bool> TestConnectionAsync(string id, string password);
}
