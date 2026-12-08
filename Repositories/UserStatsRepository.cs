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
        const string query = "UPDATE user_profiles SET can_custom_badge = 0, show_custom_badge = 0 WHERE user_id = @userId";

        using var connection = _dbContext.CreateConnection();
        await connection.ExecuteAsync(query, new { userId });
    }

    public async Task<ILookup<int, UserStats>> FindManyAsync(int[] userIds)
    {
        const string query = "SELECT user_id, client, variant, mode, pp FROM user_stats WHERE user_id IN @userIds";

        using var connection = _dbContext.CreateConnection();
        return (await connection.QueryAsync<dynamic>(query, new { userIds }))
            .Select(item => new UserStats
            {
                UserId = item.user_id,
                Client = item.client,
                Variant = item.variant,
                Mode = item.mode,
                PerformancePoints = item.pp
            })
            .ToLookup(stats => stats.UserId);
    }
}