namespace TacticalRmmMcp.Modules.Common.Security;

internal static class LogValue {
    public static string Clean(string? value) =>
        string.IsNullOrEmpty(value)
            ? ""
            : new string([.. value.Where(c => !char.IsControl(c) && c is not ('\u2028' or '\u2029'))]);

    public static string Path(string? endpoint) => Clean(endpoint?.Split('?', 2)[0]);
}
