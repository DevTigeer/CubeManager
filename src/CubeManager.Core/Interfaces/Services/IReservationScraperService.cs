using CubeManager.Core.Models;

namespace CubeManager.Core.Interfaces.Services;

public interface IReservationScraperService
{
    /// <summary>
    /// 지정 날짜의 예약 데이터를 웹에서 조회.
    /// 사이트가 403으로 거부하면 <see cref="SiteAccessBlockedException"/>을 던진다 (재시도 없음).
    /// </summary>
    Task<IEnumerable<Reservation>> FetchReservationsAsync(DateTime date);

    /// <summary>403 차단 후 자동 조회를 쉬는 시각. 쉬는 중이 아니면 null.</summary>
    DateTime? AutoFetchBlockedUntil { get; }

    /// <summary>저장된 자격증명으로 연결 테스트 (로그인 시도)</summary>
    Task<bool> TestConnectionAsync(string id, string password);
}
