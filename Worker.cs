using System.Diagnostics;
using RealistikOsu.Cron.Entities;
using RealistikOsu.Cron.Helpers;
using RealistikOsu.Cron.Repositories;
using StackExchange.Redis;

namespace RealistikOsu.Cron;

public class Worker : BackgroundService
{
    private const int ChunkSize = 500;

    private readonly string _fokaKey;
    private readonly string _banchoApiUrl;
    private readonly int _donorBadgeId;

    private readonly HttpClient _httpClient;

    private readonly ILogger<Worker> _logger;
    private readonly Statsd _statsd;
    private readonly IUserRepository _userRepository;
    private readonly ConnectionMultiplexer _redisConnectionMultiplexer;
    private readonly IFirstPlaceRepository _firstPlaceRepository;
    private readonly IScoreRepository _scoreRepository;
    private readonly IUserBadgeRepository _userBadgeRepository;
    private readonly IUserStatsRepository _userStatsRepository;

    public Worker(ILogger<Worker> logger, IConfiguration configuration, IUserRepository userRepository,
        ConnectionMultiplexer redisConnectionMultiplexer, IFirstPlaceRepository firstPlaceRepository,
        IScoreRepository scoreRepository, IUserBadgeRepository userBadgeRepository, 
        IUserStatsRepository userStatsRepository, Statsd statsd)
    {
        _fokaKey = configuration.GetValue<string>("FokaKey") ?? string.Empty;
        _banchoApiUrl = configuration.GetValue<string>("BanchoApiUrl")!;
        _donorBadgeId = configuration.GetValue<int>("DonorBadgeId");
        
        _httpClient = new HttpClient();

        _logger = logger;
        _statsd = statsd;
        _userRepository = userRepository;
        _redisConnectionMultiplexer = redisConnectionMultiplexer;
        _firstPlaceRepository = firstPlaceRepository;
        _scoreRepository = scoreRepository;
        _userBadgeRepository = userBadgeRepository;
        _userStatsRepository = userStatsRepository;
    }

    private static readonly string[] LeaderboardKeys = {
        "ripple:leaderboard:std",
        "ripple:leaderboard:taiko",
        "ripple:leaderboard:ctb",
        "ripple:leaderboard:mania",
        "ripple:leaderboard_relax:std",
        "ripple:leaderboard_relax:taiko",
        "ripple:leaderboard_relax:ctb",
        "ripple:leaderboard_ap:std",
        "ripple:leaderboard_lazer:std",
        "ripple:leaderboard_lazer:taiko",
        "ripple:leaderboard_lazer:ctb",
        "ripple:leaderboard_lazer:mania",
        "ripple:leaderboard_lazer_relax:std",
        "ripple:leaderboard_lazer_relax:taiko",
        "ripple:leaderboard_lazer_relax:ctb",
        "ripple:leaderboard_lazer_ap:std"
    };

    private delegate float PerformanceFunction(UserStats vn, UserStats rx, UserStats ap, UserStats lz, UserStats lzRx, UserStats lzAp);

    private static readonly Dictionary<string, PerformanceFunction> PerformanceKeyLookup = new Dictionary<string, PerformanceFunction>()
    {
        { "ripple:leaderboard:std", (vn, rx, ap, lz, lzRx, lzAp) => vn.standardPerformancePoints },
        { "ripple:leaderboard:taiko",  (vn, rx, ap, lz, lzRx, lzAp) => vn.taikoPerformancePoints },
        { "ripple:leaderboard:ctb",  (vn, rx, ap, lz, lzRx, lzAp) => vn.catchPerformancePoints },
        { "ripple:leaderboard:mania",  (vn, rx, ap, lz, lzRx, lzAp) => vn.maniaPerformancePoints },
        { "ripple:leaderboard_relax:std",  (vn, rx, ap, lz, lzRx, lzAp) => rx.standardPerformancePoints },
        { "ripple:leaderboard_relax:taiko",  (vn, rx, ap, lz, lzRx, lzAp) => rx.taikoPerformancePoints },
        { "ripple:leaderboard_relax:ctb",  (vn, rx, ap, lz, lzRx, lzAp) => rx.catchPerformancePoints },
        { "ripple:leaderboard_ap:std",  (vn, rx, ap, lz, lzRx, lzAp) => ap.standardPerformancePoints },
        { "ripple:leaderboard_lazer:std",  (vn, rx, ap, lz, lzRx, lzAp) => lz.standardPerformancePoints },
        { "ripple:leaderboard_lazer:taiko",  (vn, rx, ap, lz, lzRx, lzAp) => lz.taikoPerformancePoints },
        { "ripple:leaderboard_lazer:ctb",  (vn, rx, ap, lz, lzRx, lzAp) => lz.catchPerformancePoints },
        { "ripple:leaderboard_lazer:mania",  (vn, rx, ap, lz, lzRx, lzAp) => lz.maniaPerformancePoints },
        { "ripple:leaderboard_lazer_relax:std",  (vn, rx, ap, lz, lzRx, lzAp) => lzRx.standardPerformancePoints },
        { "ripple:leaderboard_lazer_relax:taiko",  (vn, rx, ap, lz, lzRx, lzAp) => lzRx.taikoPerformancePoints },
        { "ripple:leaderboard_lazer_relax:ctb",  (vn, rx, ap, lz, lzRx, lzAp) => lzRx.catchPerformancePoints },
        { "ripple:leaderboard_lazer_ap:std",  (vn, rx, ap, lz, lzRx, lzAp) => lzAp.standardPerformancePoints },
    };

    private async Task SendFokabotMessage(Dictionary<string, string> parameters)
    {
        var requestUrl = $"{_banchoApiUrl}/api/v1/fokabotMessage";
        var builder = new UriHelper(requestUrl);

        foreach (var kvp in parameters)
        {
            builder.AddParameter(kvp.Key, kvp.Value);
        }

        // The restriction has already been written, so the steps after this one must still run while bancho is down or hung.
        try
        {
            await _httpClient.GetAsync(builder.Uri);
        }
        // No token is passed to the request, so a cancellation here is always HttpClient timing out.
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(e, "Couldn't send a bot message to {user}", parameters["to"]);
        }
    }

    // Returns how many entries were removed from the global leaderboards.
    private async Task<long> RemoveFromLeaderboards(IEnumerable<User> users)
    {
        var redis = _redisConnectionMultiplexer.GetDatabase();
        var removed = 0L;

        foreach (var chunk in users.Chunk(ChunkSize))
        {
            var ids = chunk.Select(user => (RedisValue)user.Id).ToArray();
            var countries = chunk
                .Where(user => user.CountryCode != "XX")
                .GroupBy(user => user.CountryCode.ToLower(), user => (RedisValue)user.Id)
                .ToArray();

            var global = LeaderboardKeys.Select(key => redis.SortedSetRemoveAsync(key, ids)).ToArray();
            var country = LeaderboardKeys
                .SelectMany(key => countries.Select(group => redis.SortedSetRemoveAsync($"{key}:{group.Key}", group.ToArray())))
                .ToArray();

            removed += (await Task.WhenAll(global)).Sum();
            await Task.WhenAll(country);
        }

        return removed;
    }

    private async Task NotifyBan(int userId)
    {
        var redis = _redisConnectionMultiplexer.GetDatabase();
        await redis.PublishAsync("peppy:ban", userId);
    }

    private async Task RecalculateFirstPlace(string beatmapMd5, int relax, int mode)
    {
        var newBest = await _scoreRepository.FindBestAsync(beatmapMd5, relax, mode);
        if (newBest is null)
            return;

        var firstPlace = new FirstPlace
        {
            ScoreId = newBest.Id,
            UserId = newBest.UserId,
            Score = newBest.PlayScore,
            MaxCombo = newBest.MaxCombo,
            FullCombo = newBest.FullCombo,
            Mods = newBest.Mods,
            Count300 = newBest.Count300,
            Count100 = newBest.Count100,
            Count50 = newBest.Count50,
            CountKatu = newBest.CountKatu,
            CountGeki = newBest.CountGeki,
            CountMiss = newBest.CountMiss,
            SubmittedAt = newBest.SubmittedAt,
            Mode = newBest.Mode,
            Completed = newBest.Completed,
            Accuracy = newBest.Accuracy,
            PerformancePoints = newBest.PerformancePoints,
            PlayTime = newBest.PlayTime,
            BeatmapMd5 = newBest.BeatmapMd5,
            Relax = relax
        };
        await _firstPlaceRepository.CreateAsync(firstPlace);
    }
    
    private async Task RestrictExpiredFrozenUsers(IEnumerable<User> frozenUsers)
    {
        var usersToRestrict = frozenUsers.Where(user => user.FreezeExpiresAt < DateTimeOffset.Now.ToUnixTimeSeconds()).ToArray();

        foreach (var user in usersToRestrict)
        {
            user.Privileges &= ~Privileges.Public;
            user.BannedAt = (int)DateTimeOffset.Now.ToUnixTimeSeconds();
            user.BanReason = "Expired freeze timer (Cron)";
            await _userRepository.RestrictAsync(user);

            var parameters = new Dictionary<string, string>
            {
                ["k"] = _fokaKey,
                ["to"] = user.Username,
                ["msg"] =
                    "Your account has been restricted! Check with staff to see whats up." // matching panel message
            };
            await SendFokabotMessage(parameters);

            await RemoveFromLeaderboards([user]);
            await NotifyBan(user.Id);

            var firstPlaces = await _firstPlaceRepository.GetAllByUserAsync(user.Id);
            foreach (var firstPlace in firstPlaces)
            {
                await _firstPlaceRepository.DeleteAsync(firstPlace);
                await RecalculateFirstPlace(firstPlace.BeatmapMd5, firstPlace.Relax, firstPlace.Mode);
            }

            _logger.LogDebug("Restricted {user} ({user_id}) as their freeze timer expired at {time}", user.Username, user.Id, user.FreezeExpiresAt);
        }
        
        _logger.LogInformation("Restricted {count} users for expired freeze timers", usersToRestrict.Length);
    }

    private async Task RemoveExpiredDonors(IEnumerable<User> donors)
    {
        var expiredDonors = donors.Where(user => user.DonorExpiresAt < DateTimeOffset.Now.ToUnixTimeSeconds()).ToArray();

        foreach (var user in expiredDonors)
        {
            user.Privileges &= ~Privileges.Donor;
            await _userRepository.RemoveDonorAsync(user.Id);

            await _userBadgeRepository.DeleteAsync(user.Id, _donorBadgeId);
            await _userStatsRepository.HideCustomBadgeAsync(user.Id);

            _logger.LogDebug("Removed donor from {user} ({user_id}) as their donor expired at {time}", user.Username, user.Id, user.DonorExpiresAt);
        }
        
        _logger.LogInformation("Removed donor from {count} users as their donor expired", expiredDonors.Length);
    }

    private async Task RemoveInactiveUsersFromLeaderboard(IEnumerable<User> inactiveUsers)
    {
        var redis = _redisConnectionMultiplexer.GetDatabase();

        foreach (var chunk in inactiveUsers.Chunk(ChunkSize))
        {
            var ids = chunk.Select(user => (RedisValue)user.Id).ToArray();
            var boards = await Task.WhenAll(LeaderboardKeys.Select(key => redis.SortedSetScoresAsync(key, ids)));

            // It is possible to be in only one of the leaderboards.
            var ranked = chunk.Where((_, i) => boards.Any(scores => scores[i] is not null)).ToArray();

            await RemoveFromLeaderboards(ranked);

            foreach (var user in ranked)
                _logger.LogDebug("Removed {user} ({user_id}) from leaderboards due to inactivity", user.Username, user.Id);
        }
    }

    private async Task FillLeaderboards(IEnumerable<User> users)
    {
        // Probably should be in the repo but it is what it issss...
        var redis = _redisConnectionMultiplexer.GetDatabase();

        // hanayo:country_list backs the country tabs on the leaderboard page
        // (core/funcmap.go's countryList). Rebuilt from scratch every cycle,
        // same as the old python cron: incremented once per user per
        // mode/relax combo they have a nonzero leaderboard value in, so it
        // reflects activity rather than raw population.
        await redis.KeyDeleteAsync("hanayo:country_list");

        // Stats are read a chunk at a time, so a play submitted during the refill isn't overwritten with an old total.
        foreach (var chunk in users.Chunk(ChunkSize))
        {
            var ids = chunk.Select(user => user.Id).ToArray();
            var vanilla = await _userStatsRepository.FindManyAsync("users_stats", ids);
            var relax = await _userStatsRepository.FindManyAsync("rx_stats", ids);
            var autopilot = await _userStatsRepository.FindManyAsync("ap_stats", ids);
            var lazer = await _userStatsRepository.FindManyAsync("lazer_stats", ids);
            var lazerRelax = await _userStatsRepository.FindManyAsync("lazer_rx_stats", ids);
            var lazerAutopilot = await _userStatsRepository.FindManyAsync("lazer_ap_stats", ids);

            var writes = new List<Task>();

            // A freeze can expire and restrict a player while the chunk's stats load.
            foreach (var user in chunk.Where(user => user.Privileges.HasFlag(Privileges.Public)))
            {
                var vn_stats = RequireStats(vanilla, "users_stats", user.Id);
                var rx_stats = RequireStats(relax, "rx_stats", user.Id);
                var ap_stats = RequireStats(autopilot, "ap_stats", user.Id);

                // Players who never played lazer have no row.
                var lazer_stats = lazer.GetValueOrDefault(user.Id) ?? NoStats(user.Id);
                var lazer_rx_stats = lazerRelax.GetValueOrDefault(user.Id) ?? NoStats(user.Id);
                var lazer_ap_stats = lazerAutopilot.GetValueOrDefault(user.Id) ?? NoStats(user.Id);

                foreach (var key in LeaderboardKeys)
                {
                    string? countryKey = null;
                    if (user.CountryCode != "XX")
                         countryKey = $"{key}:{user.CountryCode.ToLower()}";

                    var value = PerformanceKeyLookup[key](vn_stats, rx_stats, ap_stats, lazer_stats, lazer_rx_stats, lazer_ap_stats);

                    // If we have a zero value, remove them from the lb.
                    if (value == 0)
                    {
                        writes.Add(redis.SortedSetRemoveAsync(key, user.Id));

                        if (countryKey is not null) writes.Add(redis.SortedSetRemoveAsync(countryKey, user.Id));
                        continue;
                    }

                    writes.Add(redis.SortedSetAddAsync(key, user.Id, value));
                    if (countryKey is not null) writes.Add(redis.SortedSetAddAsync(countryKey, user.Id, value));

                    if (user.CountryCode != "XX")
                        writes.Add(redis.SortedSetIncrementAsync("hanayo:country_list", user.CountryCode.ToLower(), 1));
                }
            }

            await Task.WhenAll(writes);
        }
    }

    private static UserStats RequireStats(Dictionary<int, UserStats> stats, string table, int userId) =>
        stats.GetValueOrDefault(userId) ?? throw new InvalidOperationException($"No row in {table} for user {userId}");

    private static UserStats NoStats(int userId) => new()
    {
        Id = userId,
        standardPerformancePoints = 0,
        taikoPerformancePoints = 0,
        catchPerformancePoints = 0,
        maniaPerformancePoints = 0
    };

    // Mainly to cleanup country lbs which arent always properly cleaned up.
    private async Task RemoveRestrictedLeaderboards(IEnumerable<User> users)
    {
        var deletedUsers = await RemoveFromLeaderboards(users);
        _logger.LogInformation("Removed {count} restricted users from the leaderboards.", deletedUsers);
    }

    // One-time cleanup of orphaned uppercase-suffixed country leaderboard
    // keys (e.g. ripple:leaderboard:std:US) written before FillLeaderboards
    // started lowercasing the country code to match every reader. Safe to
    // leave in permanently - a no-op once they're gone.
    private async Task CleanupLegacyUppercaseCountryKeys()
    {
        var endpoint = _redisConnectionMultiplexer.GetEndPoints().First();
        var server = _redisConnectionMultiplexer.GetServer(endpoint);
        var redis = _redisConnectionMultiplexer.GetDatabase();

        var keys = server.Keys(pattern: "ripple:leaderboard*:[A-Z][A-Z]").ToArray();
        if (keys.Length == 0)
            return;

        await redis.KeyDeleteAsync(keys);
        _logger.LogInformation("Cleaned up {count} orphaned uppercase-suffixed country leaderboard keys.", keys.Length);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await CleanupLegacyUppercaseCountryKeys();

        while (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("Worker running at: {time}", DateTimeOffset.Now);

            var started = Stopwatch.GetTimestamp();
            var users = await _userRepository.GetAllAsync();
            var donors = users.Where(user => user.Privileges.HasFlag(Privileges.Donor));
            var frozenUsers = users.Where(user => user.Frozen && user.Privileges.HasFlag(Privileges.Public));
            var inactiveUsers = users.Where(user =>
                user.LatestActivity < (DateTimeOffset.Now - TimeSpan.FromDays(60)).ToUnixTimeSeconds() && !user.Privileges.HasFlag(Privileges.PendingVerification)).ToHashSet();

            // Inactive players are left out of the refill too, otherwise it puts them straight back every
            // cycle. Logging in bumps latest_activity, so a returning player is back within one cycle.
            var activeUsers = users.Where(user =>
                user.Privileges.HasFlag(Privileges.Public) && !inactiveUsers.Contains(user));
            var restrictedUsers = users.Where(user => !user.Privileges.HasFlag(Privileges.Public));

            await Task.WhenAll(
                RemoveExpiredDonors(donors),
                RestrictExpiredFrozenUsers(frozenUsers),
                FillLeaderboards(activeUsers),
                RemoveInactiveUsersFromLeaderboard(inactiveUsers),
                RemoveRestrictedLeaderboards(restrictedUsers)
            );

            _statsd.Timing("cron.cycle.time", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            _statsd.Gauge("cron.users", users.Count());
            _statsd.Gauge("cron.users.active", activeUsers.Count());
            _statsd.Gauge("cron.users.restricted", restrictedUsers.Count());

            await Task.Delay(TimeSpan.FromMinutes(30), stoppingToken);
        }
    }
}
