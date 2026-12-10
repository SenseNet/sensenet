using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SenseNet.AdminPages.Areas.Admin.Controllers;
using SenseNet.Configuration;
using SenseNet.ContentRepository;
using SenseNet.ContentRepository.Security.ApiKeys;
using SenseNet.ContentRepository.Storage;
using SenseNet.ContentRepository.Storage.Data;
using SenseNet.ContentRepository.Storage.Security;
using SenseNet.Storage.Security;
using System.Threading.Channels;

namespace SenseNet.AdminPages
{
    public class AdminPageApiKeyManager : ApiKeyManager
    {
        private readonly IConfiguration _configuration;

        public AdminPageApiKeyManager(ILogger<AdminPageApiKeyManager> logger, IOptions<ApiKeysOptions> apiKeys,
            IConfiguration configuration, HealthCheckerKeyValidator healthKey = null) : base(logger, apiKeys, healthKey)
        {
            _configuration = configuration;
        }

        public override async Task<IUser> GetUserByApiKeyAsync(string apiKey, CancellationToken cancel)
        {
            if (string.IsNullOrEmpty(apiKey))
                return null;

            if (_healthKey.Matches(apiKey))
                return _healthKey.IsValid(apiKey) ? HealthCheckerUser.Instance : null;

            var token = await GetTokenAsync(apiKey, cancel).ConfigureAwait(false);

            if (token == null || token.UserId == 0 || token.ExpirationDate <= DateTime.UtcNow)
                return null;
            AssertPermissions(token.UserId);

            try
            {
                return await Node.LoadAsync<User>(token.UserId, cancel);
            }
            catch
            {
                return await LoadUserAsync(token.UserId, cancel);
            }

        }

        private async Task<IUser> LoadUserAsync(int userId, CancellationToken cancel)
        {
            var paths = _configuration.GetSection("sensenet:authentication:AdminPagesUsers")
                .Get<string[]>() ?? Array.Empty<string>();
            var data = await Providers.Instance.DataStore.LoadAdminPageUsersAsync(paths, cancel);

            var userData = data.FirstOrDefault(d => d.NodeId == userId);
            if (userData == null)
                return null;

            return new AdminPageUser
            {
                Email = "",
                Enabled = userData.Enabled,
                Domain = userData.Domain,
                FullName = userData.LoginName,
                Id = userId,
                IsAuthenticated = true,
                Name = userData.LoginName,
                Path = userData.Path,
                Username = userData.Domain + "\\" + userData.LoginName,
            };
        }
    }
}
