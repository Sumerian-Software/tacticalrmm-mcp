using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.TacticalRmm.Caching;
using TacticalRmmMcp.Modules.TacticalRmm.Services;
using TacticalRmmMcp.Tests.TestDoubles;

namespace TacticalRmmMcp.Tests;

internal static class TacticalRmmTestHelpers {
    internal const string ApiUrl = "https://api.example.com";

    internal static AppConfig Config(string tokenPath = "./data/tokens.json") => new() {
        AuthBaseUrl = "http://localhost:3000",
        PublicBaseUrl = "http://localhost:3000",
        HttpPort = 3000,
        TacticalRmm = new TacticalRmmSettings {
            Url = ApiUrl,
            TokenStorePath = tokenPath,
            SsoBaseUrl = "https://mcp.example.com/sso",
            SsoCookieDomain = "example.com"
        }
    };

    internal sealed class Fixture : IAsyncDisposable {
        private readonly string _tempDir;
        private readonly HttpClient _httpClient;
        private readonly ILoggerFactory _loggerFactory;
        private readonly McpAuthenticationService _authService;

        public StubHttpHandler Handler { get; }
        public TacticalRmmClientFactory Factory { get; }
        public HttpContextAccessor ContextAccessor { get; } = new();
        public ITokenStore TokenStore { get; }
        public AppConfig Config { get; }

        private Fixture(
            string tempDir, AppConfig config, ITokenStore tokenStorage, StubHttpHandler handler, HttpClient httpClient,
            ILoggerFactory loggerFactory, TacticalRmmReadCache? readCache, TimeProvider? time) {
            _tempDir = tempDir;
            Config = config;
            TokenStore = tokenStorage;
            Handler = handler;
            _httpClient = httpClient;
            _loggerFactory = loggerFactory;
            _authService = new McpAuthenticationService(tokenStorage, NullLogger<McpAuthenticationService>.Instance);
            Factory = CreateFactory(readCache, time);
        }

        public static async Task<Fixture> CreateAsync(
            StubHttpHandler handler, ILoggerFactory? loggerFactory = null, TacticalRmmReadCache? readCache = null,
            string? apiKey = null, TimeProvider? time = null) {
            var tempDir = Path.Combine(Path.GetTempPath(), "tacticalrmm-mcp-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var config = TacticalRmmTestHelpers.Config(Path.Combine(tempDir, "tokens.json"));
            config.TacticalRmm.ApiKey = apiKey;

            var dp = DataProtectionProvider.Create("TacticalRmmMcp.Tests");
            var tokenStorage = new FileTokenStore(config, dp, NullLogger<FileTokenStore>.Instance);

            var httpClient = new HttpClient(handler) { BaseAddress = new Uri(ApiUrl) };
            await Task.CompletedTask;
            return new Fixture(tempDir, config, tokenStorage, handler, httpClient,
                loggerFactory ?? NullLoggerFactory.Instance, readCache, time);
        }

        public TacticalRmmClientFactory CreateFactory(TacticalRmmReadCache? readCache, TimeProvider? time = null) =>
            new(Config.TacticalRmm, _authService, TokenStore, new SingleHttpClientFactory(_httpClient), _loggerFactory, readCache, time);

        public async Task<HttpContext> SignInAsync(string knoxToken, long? expiresAt = null, string principal = "tester", string? clientId = null) {
            var credential = TacticalRmmCredential.Knox(knoxToken);
            var expiry = expiresAt ?? DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();
            var issued = await TokenStore.CreateSessionAsync(credential, "", expiry, principal, desktop: true, clientId: clientId);
            var context = new DefaultHttpContext();
            _authService.StoreSessionInContext(context, issued.SessionId, credential, null, expiry);
            ContextAccessor.HttpContext = context;
            return context;
        }

        public async ValueTask DisposeAsync() {
            TokenStore.Dispose();
            await Task.Run(() => {
                try {
                    Directory.Delete(_tempDir, recursive: true);
                } catch (IOException) {
                } catch (UnauthorizedAccessException) {
                }
            }).ConfigureAwait(false);
        }
    }
}
