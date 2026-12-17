using TacticalRmmMcp.Modules.Channel;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Hosting;

DotNetEnv.Env.NoClobber().Load();

if (args.Contains(ChannelHost.Flag)) {
    return await ChannelHost.RunAsync().ConfigureAwait(false);
}

var appConfig = AppConfig.LoadFromEnvironment();
var startedAt = DateTime.UtcNow;
var logFormat = (Environment.GetEnvironmentVariable("LOG_FORMAT") ?? "text").ToLowerInvariant();

return args.Contains("--http")
    ? await HttpHost.RunAsync(args, appConfig, startedAt, logFormat).ConfigureAwait(false)
    : await StdioHost.RunAsync(args, appConfig, startedAt, logFormat).ConfigureAwait(false);
