using System.Data;
using Dapper;

namespace CubeManager.Data.Migrations;

/// <summary>이용권 구분(무료/50%/30%) 추가. 기존 발급분은 기본값 100(무료)으로 유지된다.</summary>
public class V028_FreePassDiscount : IMigration
{
    public int Version => 28;
    public string Description => "free_passes에 할인율(discount_rate) 컬럼 추가";

    public void Execute(IDbConnection conn, IDbTransaction tx)
    {
        var columns = conn.Query<string>(
            "SELECT name FROM pragma_table_info('free_passes')", transaction: tx);

        if (!columns.Contains("discount_rate"))
            conn.Execute(
                "ALTER TABLE free_passes ADD COLUMN discount_rate INTEGER NOT NULL DEFAULT 100",
                transaction: tx);
    }
}
