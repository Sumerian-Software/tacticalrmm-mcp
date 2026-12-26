using System.Diagnostics;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Common.Security;
using TacticalRmmMcp.Modules.TacticalRmm.Caching;
using TacticalRmmMcp.Modules.TacticalRmm.RawApi;
using TacticalRmmMcp.Modules.TacticalRmm.Services;

namespace TacticalRmmMcp.Modules.Mcp;

internal static class McpServerSetup {
    internal static IServiceCollection AddMcpSessionInstructions(this IServiceCollection services) {
        services.AddSingleton<IConfigureOptions<McpServerOptions>, McpServerInstructionsConfigurer>();
        services.AddSingleton<IPostConfigureOptions<McpServerOptions>, McpToolsetConfigurer>();
        services.Configure<McpServerOptions>(options =>
            options.ServerInfo = new Implementation { Name = McpRuntime.ServerName, Version = McpRuntime.Version });
        return services;
    }

    internal static IMcpServerBuilder AddMcpToolPolicies(this IMcpServerBuilder builder) =>
        builder.WithRequestFilters(filters => {
            filters.AddListToolsFilter(ToolAccessFilter);
            filters.AddCallToolFilter(ToolAuditFilter);
            filters.AddGetPromptFilter(PromptAccessFilter);
            filters.AddReadResourceFilter(ResourceAccessFilter);
        });

    internal static void ConfigureHttpSessionInstructions(HttpServerTransportOptions options) {
        options.ConfigureSessionOptions = async (context, mcpOptions, cancellationToken) => {
            var config = context.RequestServices.GetRequiredService<AppConfig>();
            var tokenStore = context.RequestServices.GetRequiredService<ITokenStore>();
            var readOnly = context.RequestServices.GetService<ApiPolicy>()?.Options.ReadOnly ?? false;
            mcpOptions.ServerInstructions = await McpSessionInstructions
                .BuildForHttpSessionAsync(context, config, tokenStore, readOnly, cancellationToken).ConfigureAwait(false);
        };
    }

    private static McpRequestFilter<ListToolsRequestParams, ListToolsResult> ToolAccessFilter =>
        next => async (context, cancellationToken) => {
            var result = await next(context, cancellationToken).ConfigureAwait(false);
            var services = context.Services ?? context.Server.Services
                ?? throw new InvalidOperationException("MCP tool list has no service provider.");
            var readOnly = services.GetRequiredService<ApiPolicy>().Options.ReadOnly;
            var tools = result.Tools.Where(t => !readOnly || !McpToolsets.IsWrite(t.Name)).ToList();
            var client = await services.GetRequiredService<TacticalRmmClientFactory>()
                .CreateClientAsync(services.GetService<IHttpContextAccessor>()?.HttpContext, cancellationToken).ConfigureAwait(false);
            var denied = await services.GetRequiredService<McpRolePermissions>()
                .DeniedAsync(client, tools.Select(t => t.Name), cancellationToken).ConfigureAwait(false);
            result.Tools = [.. tools.Where(t => !denied.Contains(t.Name))];
            result.CacheScope = CacheScope.Private;
            return result;
        };

    private static McpRequestFilter<CallToolRequestParams, CallToolResult> ToolAuditFilter =>
        next => async (context, cancellationToken) => {
            var result = await ToolAuditCore(next)(context, cancellationToken).ConfigureAwait(false);
            if (context.MatchedPrimitive is McpServerTool tool && result.Meta?.ContainsKey(McpToolRisk.MetaKey) != true) {
                McpToolRisk.Annotate(result, tool.ProtocolTool, context.Params?.Arguments);
            }
            return result;
        };

    private static McpRequestFilter<CallToolRequestParams, CallToolResult> ToolAuditCore =>
        next => async (context, cancellationToken) => {
            var request = context.Params!;
            var tool = request.Name ?? "unknown";
            var services = context.Services ?? context.Server.Services
                ?? throw new InvalidOperationException("MCP tool call has no service provider.");
            if (!services.GetRequiredService<McpToolsets>().IsAllowed(tool)) {
                return ErrorResult($"Tool '{tool}' is not enabled on this deployment.");
            }

            var logger = services.GetRequiredService<ILogger<ToolAuditMarker>>();
            var tokenStore = services.GetRequiredService<ITokenStore>();
            var httpAccessor = services.GetService<IHttpContextAccessor>();
            var user = ToolAuditHelper.ResolveUserHint(httpAccessor?.HttpContext, tokenStore);
            var argsHash = ToolAuditHelper.HashArgs(request.Arguments);
            var traceId = Activity.Current?.TraceId.ToString() ?? "none";
            var started = DateTimeOffset.UtcNow;

            if (McpToolsets.IsWrite(tool) && services.GetRequiredService<ApiPolicy>().Options.ReadOnly) {
                logger.ToolAudit(user, tool, argsHash, started, traceId, "rejected");
                Activity.Current?.SetTag("mcp.tool.status", "rejected");
                return ErrorResult(
                    $"Invalid request: the server is read-only ({ApiPolicyOptions.ReadOnlyEnv}=true), so {tool} can't change Tactical RMM.");
            }

            if (context.MatchedPrimitive is McpServerTool toolToCheck) {
                McpToolArguments.Normalize(toolToCheck.ProtocolTool.InputSchema, request.Arguments);
            }
            if (context.MatchedPrimitive is McpServerTool matched
                && McpToolArguments.Problem(matched.ProtocolTool.InputSchema, request.Arguments) is { } problem) {
                logger.ToolAudit(user, tool, argsHash, started, traceId, "rejected");
                Activity.Current?.SetTag("mcp.tool.status", "rejected");
                return ErrorResult($"Invalid request: {problem}");
            }

            var limits = services.GetService<McpToolLimits>() ?? McpToolLimits.Default;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(limits.CallTimeout);
            try {
                using var cacheObservation = TacticalRmmCacheObservation.Begin();
                var result = await next(context, deadline.Token).ConfigureAwait(false);
                if (context.MatchedPrimitive is McpServerTool executed) {
                    McpToolRisk.Annotate(result, executed.ProtocolTool, request.Arguments);
                }
                TacticalRmmCacheObservation.AppendNotice(result, cacheObservation.OldestHit, DateTimeOffset.UtcNow);
                McpToolLimits.LimitText(result);
                var status = result.IsError == true ? "error" : "ok";
                logger.ToolAudit(user, tool, argsHash, started, traceId, status);
                Activity.Current?.SetTag("mcp.tool", tool);
                Activity.Current?.SetTag("mcp.tool.args_hash", argsHash);
                Activity.Current?.SetTag("mcp.tool.status", status);
                Activity.Current?.SetTag("mcp.user", user);
                return result;
            } catch (InputRequiredException) {
                logger.ToolAudit(user, tool, argsHash, started, traceId, "input_required");
                Activity.Current?.SetTag("mcp.tool.status", "input_required");
                throw;
            } catch (TacticalRmmApiException ex) {
                logger.ToolAudit(user, tool, argsHash, started, traceId, "error");
                Activity.Current?.SetTag("mcp.tool.status", "error");
                return new CallToolResult {
                    IsError = true,
                    Content = [new TextContentBlock { Text = $"Tactical RMM error: {ex.Message}" }]
                };
            } catch (ToolInputException ex) {
                logger.ToolAudit(user, tool, argsHash, started, traceId, "rejected");
                Activity.Current?.SetTag("mcp.tool.status", "rejected");
                return new CallToolResult {
                    IsError = true,
                    Content = [new TextContentBlock { Text = $"Invalid request: {ex.Message}" }]
                };
            } catch (ArgumentException ex) when (McpToolArguments.IsBindingError(ex)) {
                logger.ToolAudit(user, tool, argsHash, started, traceId, "rejected");
                Activity.Current?.SetTag("mcp.tool.status", "rejected");
                return ErrorResult($"Invalid request: {McpToolArguments.BindingMessage(ex)}");
            } catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested) {
                logger.ToolAudit(user, tool, argsHash, started, traceId, "timeout");
                Activity.Current?.SetTag("mcp.tool.status", "timeout");
                return ErrorResult(limits.CallTimeoutMessage());
            } catch (TaskCanceledException ex) when (ex.InnerException is TimeoutException && !cancellationToken.IsCancellationRequested) {
                logger.ToolAudit(user, tool, argsHash, started, traceId, "timeout");
                Activity.Current?.SetTag("mcp.tool.status", "timeout");
                return ErrorResult(ex.InnerException.Message is { Length: > 0 } message ? message : McpToolLimits.RequestTimeoutMessage());
            } catch (Exception ex) {
                logger.ToolAuditFailed(ex, user, tool, argsHash, started, traceId, "exception");
                Activity.Current?.SetTag("mcp.tool.status", "exception");
                throw;
            }
        };

    private static McpRequestFilter<GetPromptRequestParams, GetPromptResult> PromptAccessFilter =>
        next => (context, cancellationToken) => {
            var name = context.Params?.Name ?? "";
            var services = context.Services ?? context.Server.Services
                ?? throw new InvalidOperationException("MCP prompt request has no service provider.");
            if (!TacticalRmmMcpPrompts.IsAllowed(name, services.GetRequiredService<McpToolsets>())) {
                throw new ModelContextProtocol.McpException($"Prompt '{name}' is not enabled on this deployment.");
            }
            return next(context, cancellationToken);
        };

    private static McpRequestFilter<ReadResourceRequestParams, ReadResourceResult> ResourceAccessFilter =>
        next => async (context, cancellationToken) => {
            var uri = context.Params?.Uri ?? "";
            var services = context.Services ?? context.Server.Services
                ?? throw new InvalidOperationException("MCP resource request has no service provider.");
            if (!TacticalRmmMcpResources.IsUriAllowed(uri, services.GetRequiredService<McpToolsets>())) {
                throw new ModelContextProtocol.McpException($"Resource '{uri}' is not enabled on this deployment.");
            }
            var result = await next(context, cancellationToken).ConfigureAwait(false);
            result.CacheScope = CacheScope.Private;
            return result;
        };

    private static CallToolResult ErrorResult(string text) =>
        new() { IsError = true, Content = [new TextContentBlock { Text = text }] };

    private sealed class McpServerInstructionsConfigurer(
        AppConfig config,
        ITokenStore tokenStore,
        ApiPolicy policy) : IConfigureOptions<McpServerOptions> {
        public void Configure(McpServerOptions options) {
            // IConfigureOptions is synchronous and runs once at stdio startup.
            var authenticated = config.TacticalRmm.UsesApiKey || tokenStore.HasValidTokensAsync().GetAwaiter().GetResult();
            options.ServerInstructions = McpSessionInstructions.Build(config, authenticated, McpRuntime.HostMode, policy.Options.ReadOnly);
        }
    }

    private sealed class McpToolsetConfigurer(TacticalRmmCacheOptions cacheOptions, McpToolsets toolsets) : IPostConfigureOptions<McpServerOptions> {
        public void PostConfigure(string? name, McpServerOptions options) {
            if (options.ToolCollection is { } tools) {
                var unmapped = tools.Select(t => t.ProtocolTool.Name).Where(n => !McpToolsets.Tools.ContainsKey(n)).ToList();
                if (unmapped.Count > 0) {
                    throw new InvalidOperationException($"MCP tools without a toolset: {string.Join(", ", unmapped)}.");
                }
                var hidden = tools.Where(t => !toolsets.IsAllowed(t.ProtocolTool.Name) ||
                    (!cacheOptions.IsEnabled && t.ProtocolTool.Name == TacticalRmmCacheObservation.ClearCacheToolName)).ToList();
                foreach (var tool in hidden) {
                    tools.Remove(tool);
                }
                foreach (var tool in tools) {
                    tool.ProtocolTool.InputSchema = McpToolSchemas.Compact(tool.ProtocolTool.InputSchema);
                }
            }
            if (options.PromptCollection is { } prompts) {
                var hiddenPrompts = prompts.Where(p => !TacticalRmmMcpPrompts.IsAllowed(p.ProtocolPrompt.Name, toolsets)).ToList();
                foreach (var prompt in hiddenPrompts) {
                    prompts.Remove(prompt);
                }
            }
            if (options.ResourceCollection is { } resources) {
                var hiddenResources = resources
                    .Where(r => !TacticalRmmMcpResources.IsNameAllowed(r.ProtocolResource?.Name ?? r.ProtocolResourceTemplate?.Name, toolsets))
                    .ToList();
                foreach (var resource in hiddenResources) {
                    resources.Remove(resource);
                }
            }
        }
    }

    private sealed class ToolAuditMarker { }
}
