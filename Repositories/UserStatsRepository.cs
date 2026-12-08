using Dapper;
using RealistikOsu.Cron.Context;
using RealistikOsu.Cron.Entities;

namespace RealistikOsu.Cron.Repositories;

public class UserStatsRepository : IUserStatsRepository
{
    private readonly DapperContext _dbContext;

    public UserStatsRepository(DapperContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task HideCustomBadgeAsync(int userId)
    {
        const string query = "UPDATE users_stats SET can_custom_badge = 0, show_custom_badge = 0 WHERE id = @userId";

        using var connection = _dbContext.CreateConnection();
        await connection.ExecuteAsync(query, new { userId });
    }

    public async Task<Dictionary<int, UserStats>> FindManyAsync(string table, int[] userIds)
    {
        string query = $"SELECT id, pp_std, pp_taiko, pp_ctb, pp_mania FROM {table} WHERE id IN @userIds";

        using var connection = _dbContext.CreateConnection();
        return (await connection.QueryAsync<dynamic>(query, new { userIds }))
            .Select(item => new UserStats
            {
                Id = item.id,
                standardPerformancePoints = item.pp_std,
                taikoPerformancePoints = item.pp_taiko,
                catchPerformancePoints = item.pp_ctb,
                maniaPerformancePoints = item.pp_mania
            })
            .ToDictionary(stats => stats.Id);
    }
}