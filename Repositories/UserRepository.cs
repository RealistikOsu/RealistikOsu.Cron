using Dapper;
using RealistikOsu.Cron.Context;
using RealistikOsu.Cron.Entities;

namespace RealistikOsu.Cron.Repositories;

public class UserRepository : IUserRepository
{
    private readonly DapperContext _dbContext;

    public UserRepository(DapperContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<List<User>> GetAllAsync()
    {
        const string query =
            "SELECT id, username, country, privileges, latest_activity, ban_reason, ban_datetime, donor_expire, frozen, freezedate FROM users";

        using var connection = _dbContext.CreateConnection();
        var users = (await connection.QueryAsync<dynamic>(query))
            .Select(item => new User
        {
            Id = item.id,
            Username = item.username,
            CountryCode = item.country,
            Privileges = (Privileges)item.privileges,
            LatestActivity = item.latest_activity,
            BanReason = item.ban_reason,
            BannedAt = int.Parse(item.ban_datetime),
            DonorExpiresAt = item.donor_expire,
            Frozen = item.frozen == 1,
            FreezeExpiresAt = item.freezedate
        });

        return users.ToList();
    }

    // Only the columns being changed are written, as the row may have moved on since the cycle loaded it.
    public async Task RestrictAsync(User user)
    {
        const string query =
            "UPDATE users SET privileges = privileges & ~@Public, ban_datetime = @BannedAt, ban_reason = @BanReason WHERE id = @Id";

        using var connection = _dbContext.CreateConnection();
        await connection.ExecuteAsync(query, new { user.Id, user.BannedAt, user.BanReason, Public = (int)Privileges.Public });
    }

    public async Task RemoveDonorAsync(int userId)
    {
        const string query = "UPDATE users SET privileges = privileges & ~@Donor WHERE id = @userId";

        using var connection = _dbContext.CreateConnection();
        await connection.ExecuteAsync(query, new { userId, Donor = (int)Privileges.Donor });
    }
}