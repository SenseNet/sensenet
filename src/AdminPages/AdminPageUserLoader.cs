using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using SenseNet.Configuration;
using SenseNet.ContentRepository.Storage.DataModel;

namespace SenseNet.AdminPages;

public sealed class AdminPageUserLoader(IConfiguration configuration) : IDisposable
{
    private const string CacheKey = "AdminPageUsers";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(2);
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly SemaphoreSlim _loadLock = new(1, 1);

    public async Task<IReadOnlyList<AdminPageUserData>> LoadAsync(CancellationToken cancel)
    {
        await _loadLock.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            var paths = configuration.GetSection("sensenet:authentication:AdminPagesUsers").Get<string[]>() ?? [];
            if (_cache.TryGetValue<CachedUsers>(CacheKey, out var cached) &&
                cached != null && paths.SequenceEqual(cached.Paths, StringComparer.OrdinalIgnoreCase))
                return cached.Users;

            var users = await Providers.Instance.DataStore.LoadAdminPageUsersAsync(paths, cancel).ConfigureAwait(false);
            _cache.Set(CacheKey, new CachedUsers(paths, users), CacheDuration);
            return users;
        }
        finally
        {
            _loadLock.Release();
        }
    }

    public void Dispose()
    {
        _cache.Dispose();
        _loadLock.Dispose();
    }

    private sealed record CachedUsers(string[] Paths, IReadOnlyList<AdminPageUserData> Users);
}
