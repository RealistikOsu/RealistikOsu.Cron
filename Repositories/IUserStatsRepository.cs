using RealistikOsu.Cron.Entities;

namespace RealistikOsu.Cron.Repositories;

public interface IUserStatsRepository
{
    Task HideCustomBadgeAsync(int userId);
    Task<ILookup<int, UserStats>> FindManyAsync(int[] userIds);
}