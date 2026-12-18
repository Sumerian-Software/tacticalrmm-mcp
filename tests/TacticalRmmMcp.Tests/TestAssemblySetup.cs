using System.Runtime.CompilerServices;

namespace TacticalRmmMcp.Tests;

internal static class TestAssemblySetup {
    [ModuleInitializer]
    internal static void Init() {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TRMM_DPKEY_SECRET"))) {
            Environment.SetEnvironmentVariable("TRMM_DPKEY_SECRET", "test-key-ring-secret-0123456789abcdef0123");
        }
    }
}
