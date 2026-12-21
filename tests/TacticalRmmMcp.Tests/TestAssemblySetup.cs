using System.Runtime.CompilerServices;
using Microsoft.Extensions.Configuration;
using TacticalRmmMcp.Modules.Common.Models;

namespace TacticalRmmMcp.Tests;

internal static class TestAssemblySetup {
    [ModuleInitializer]
    internal static void Init() {
        AppSettings.UserSecrets = new ConfigurationBuilder().Build();
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TRMM_DPKEY_SECRET"))) {
            Environment.SetEnvironmentVariable("TRMM_DPKEY_SECRET", "test-key-ring-secret-0123456789abcdef0123");
        }
    }
}
