using RealistikOsu.Cron.Entities;

namespace RealistikOsu.Cron.Repositories;

public interface IUserRepository
{
    public Task<List<User>> GetAllAsync();

    public Task RestrictAsync(User user);
    Task RemoveDonorAsync(int userId);
}