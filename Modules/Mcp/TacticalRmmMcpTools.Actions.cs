using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.TacticalRmm.Caching;
using TacticalRmmMcp.Modules.TacticalRmm.RawApi;
using TacticalRmmMcp.Modules.TacticalRmm.Services;

namespace TacticalRmmMcp.Modules.Mcp;

/// <summary>
/// Tools that act on endpoints. Without confirm=true each returns a preview naming the agent and what would run;
/// clients that support elicitation are asked directly.
/// </summary>
internal partial class TacticalRmmMcpTools {
    private const string ConfirmHint = "Nothing ran. Show this to the user; if they approve, call again with the same arguments, " +
                                       "confirm=true and this confirmation_token. It works once, for this exact action, within 5 minutes.";

    private static string TokenProblem(ApiConfirmationResult result) => result switch {
        ApiConfirmationResult.Expired => "That confirmation_token expired.",
        ApiConfirmationResult.Replayed => "That confirmation_token was already used.",
        ApiConfirmationResult.Mismatch => "That confirmation_token is for a different action or arguments.",
        _ => "That confirmation_token isn't valid.",
    };

    private static readonly string[] CommandShells = ["cmd", "powershell", "bash", "custom"];

    [McpServerTool(ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description("Run a shell command on an agent and wait for its output (Tactical RMM 'Send command'). The client asks the user to approve, then it runs; a client that can't ask gets a preview and a confirmation_token instead. " +
                 "Confirm the agent and the exact command with the user first.")]
    public static Task<string> TrmmRunCommand(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        ApiPolicy policy,
        [Description("Agent id")] string agent_id,
        [Description("The command to run")] string command,
        [Description("Shell: cmd, powershell (Windows), bash (Linux/macOS) or custom")] string shell,
        [Description("Seconds to wait for output (5 to about 185, the tool call limit less 15 s; default 30)")] int timeout = 30,
        [Description("Path of the shell binary when shell=custom")] string? custom_shell = null,
        [Description("Run as the logged-in user instead of SYSTEM/root (Windows only)")] bool run_as_user = false,
        [Description("Only after a preview: true, with its confirmation_token, to do it")] bool confirm = false,
        [Description("With confirm=true: the confirmation_token from this action's preview")] string? confirmation_token = null,
        RequestContext<CallToolRequestParams>? context = null,
        ApiConfirmationTokens? tokens = null,
        McpToolLimits? limits = null,
        CancellationToken cancellationToken = default) =>
        RunActionAsync(clientFactory, httpContextAccessor, appConfig, policy, context, tokens, confirm, confirmation_token,
            RunCommandPlan(agent_id, command, shell, timeout, custom_shell, run_as_user, limits), cancellationToken);

    internal static WritePlan RunCommandPlan(
        string agent_id, string command, string shell, int timeout, string? custom_shell, bool run_as_user, McpToolLimits? limits) {
        var id = AgentId(agent_id);
        var cmd = Blank(command) ?? throw new ToolInputException("command is required");
        var sh = Blank(shell)?.ToLowerInvariant();
        if (sh is null || !CommandShells.Contains(sh, StringComparer.Ordinal)) {
            throw new ToolInputException($"shell must be one of {string.Join(", ", CommandShells)}");
        }
        if (sh == "custom" && Blank(custom_shell) is null) {
            throw new ToolInputException("custom_shell is required when shell=custom");
        }
        var seconds = AgentWait(timeout, limits);
        return new WritePlan("POST", $"/agents/{id}/cmd/", id,
            $"run `{cmd}` with {(sh == "custom" ? $"custom shell {custom_shell}" : sh)} as {(run_as_user ? "the logged-in user" : "SYSTEM/root")} on agent {id}") {
            Body = new { shell = sh, cmd, timeout = seconds, custom_shell = Blank(custom_shell), run_as_user },
            RequestTimeout = AgentRequestTimeout(seconds)
        };
    }

    [McpServerTool(ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description("Run a script from the Tactical RMM library on an agent and wait for its output. The client asks the user to approve, then it runs; a client that can't ask gets a preview and a confirmation_token instead. " +
                 "Find the script with trmm_list_scripts; confirm the agent, script and arguments with the user first.")]
    public static Task<string> TrmmRunScript(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        ApiPolicy policy,
        [Description("Agent id")] string agent_id,
        [Description("Script id from trmm_list_scripts")] int script_id,
        [Description("Script arguments, one per item")] string[]? args = null,
        [Description("Environment variables as NAME=value, one per item")] string[]? env_vars = null,
        [Description("Seconds to wait for output (5 to about 185, the tool call limit less 15 s; default 90)")] int timeout = 90,
        [Description("Run as the logged-in user instead of SYSTEM/root (Windows only)")] bool run_as_user = false,
        [Description("Only after a preview: true, with its confirmation_token, to do it")] bool confirm = false,
        [Description("With confirm=true: the confirmation_token from this action's preview")] string? confirmation_token = null,
        RequestContext<CallToolRequestParams>? context = null,
        ApiConfirmationTokens? tokens = null,
        McpToolLimits? limits = null,
        CancellationToken cancellationToken = default) =>
        RunActionAsync(clientFactory, httpContextAccessor, appConfig, policy, context, tokens, confirm, confirmation_token,
            RunScriptPlan(agent_id, script_id, args, env_vars, timeout, run_as_user, limits), cancellationToken);

    internal static WritePlan RunScriptPlan(
        string agent_id, int script_id, string[]? args, string[]? env_vars, int timeout, bool run_as_user, McpToolLimits? limits) {
        var id = AgentId(agent_id);
        var script = Positive(script_id, "script_id");
        var seconds = AgentWait(timeout, limits);
        return new WritePlan("POST", $"/agents/{id}/runscript/", id,
            $"run script {script.ToString(CultureInfo.InvariantCulture)} as {(run_as_user ? "the logged-in user" : "SYSTEM/root")} on agent {id}"
                + (args is { Length: > 0 } ? $" with args {string.Join(' ', args)}" : "")
                + (env_vars is { Length: > 0 } ? $" and environment variables {string.Join(", ", env_vars)}" : "")) {
            Body = new {
                script,
                output = "wait",
                args = args ?? [],
                env_vars = env_vars ?? [],
                timeout = seconds,
                run_as_user,
                run_on_server = false
            },
            RequestTimeout = AgentRequestTimeout(seconds)
        };
    }

    [McpServerTool(ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description("Reboot an agent now, or schedule a reboot (Windows) at a time in the agent's local time zone. The client asks the user to approve, then it runs; a client that can't ask gets a preview and a confirmation_token instead.")]
    public static Task<string> TrmmRebootAgent(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        ApiPolicy policy,
        [Description("Agent id")] string agent_id,
        [Description("Optional local time to reboot at, YYYY-MM-DDTHH:MM; omit to reboot now")] string? at = null,
        [Description("Only after a preview: true, with its confirmation_token, to do it")] bool confirm = false,
        [Description("With confirm=true: the confirmation_token from this action's preview")] string? confirmation_token = null,
        RequestContext<CallToolRequestParams>? context = null,
        ApiConfirmationTokens? tokens = null,
        CancellationToken cancellationToken = default) =>
        RunActionAsync(clientFactory, httpContextAccessor, appConfig, policy, context, tokens, confirm, confirmation_token,
            RebootPlan(agent_id, at), cancellationToken);

    internal static WritePlan RebootPlan(string agent_id, string? at) {
        var id = AgentId(agent_id);
        if (Blank(at) is { } when) {
            if (!DateTime.TryParseExact(when, "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) {
                throw new ToolInputException("at must be YYYY-MM-DDTHH:MM in the agent's local time");
            }
            return new WritePlan("PATCH", $"/agents/{id}/reboot/", id, $"schedule a reboot of agent {id} at {when} (agent local time)") {
                Body = new { datetime = when }
            };
        }
        return new WritePlan("POST", $"/agents/{id}/reboot/", id, $"reboot agent {id} now");
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Run all of an agent's checks now. The client asks the user to approve, then it runs; a client that can't ask gets a preview and a confirmation_token instead.")]
    public static Task<string> TrmmRunChecks(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        ApiPolicy policy,
        [Description("Agent id")] string agent_id,
        [Description("Only after a preview: true, with its confirmation_token, to do it")] bool confirm = false,
        [Description("With confirm=true: the confirmation_token from this action's preview")] string? confirmation_token = null,
        RequestContext<CallToolRequestParams>? context = null,
        ApiConfirmationTokens? tokens = null,
        CancellationToken cancellationToken = default) =>
        RunActionAsync(clientFactory, httpContextAccessor, appConfig, policy, context, tokens, confirm, confirmation_token,
            RunChecksPlan(agent_id), cancellationToken);

    internal static WritePlan RunChecksPlan(string agent_id) {
        var id = AgentId(agent_id);
        return new WritePlan("POST", $"/checks/{id}/run/", id, $"run all checks on agent {id}");
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Run an automated task now. For a task that comes from a policy, pass the agent_id to run it on. The client asks the user to approve, then it runs; a client that can't ask gets a preview and a confirmation_token instead.")]
    public static Task<string> TrmmRunTask(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        ApiPolicy policy,
        [Description("Task id from trmm_list_agent_tasks")] int task_id,
        [Description("Agent id; required for policy tasks")] string? agent_id = null,
        [Description("Only after a preview: true, with its confirmation_token, to do it")] bool confirm = false,
        [Description("With confirm=true: the confirmation_token from this action's preview")] string? confirmation_token = null,
        RequestContext<CallToolRequestParams>? context = null,
        ApiConfirmationTokens? tokens = null,
        CancellationToken cancellationToken = default) =>
        RunActionAsync(clientFactory, httpContextAccessor, appConfig, policy, context, tokens, confirm, confirmation_token,
            RunTaskPlan(task_id, agent_id), cancellationToken);

    internal static WritePlan RunTaskPlan(int task_id, string? agent_id) {
        var task = Positive(task_id, "task_id");
        var agent = Blank(agent_id) is { } raw ? AgentId(raw) : null;
        return new WritePlan("POST", $"/tasks/{task.ToString(CultureInfo.InvariantCulture)}/run/", agent,
            $"run task {task.ToString(CultureInfo.InvariantCulture)}" + (agent is null ? "" : $" on agent {agent}")) {
            Body = agent is null ? null : new { agent_id = agent }
        };
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Start, stop or restart a Windows service on an agent. The client asks the user to approve, then it runs; a client that can't ask gets a preview and a confirmation_token instead. " +
                 "Once run, read_back gives the service's status afterwards.")]
    public static Task<string> TrmmServiceAction(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        ApiPolicy policy,
        [Description("Agent id")] string agent_id,
        [Description("Service name (not display name), from trmm_list_agent_services")] string service,
        [Description("start, stop or restart")] string action,
        [Description("Only after a preview: true, with its confirmation_token, to do it")] bool confirm = false,
        [Description("With confirm=true: the confirmation_token from this action's preview")] string? confirmation_token = null,
        RequestContext<CallToolRequestParams>? context = null,
        ApiConfirmationTokens? tokens = null,
        CancellationToken cancellationToken = default) =>
        RunActionAsync(clientFactory, httpContextAccessor, appConfig, policy, context, tokens, confirm, confirmation_token,
            ServiceActionPlan(agent_id, service, action), cancellationToken);

    internal static WritePlan ServiceActionPlan(string agent_id, string service, string action) {
        var id = AgentId(agent_id);
        var name = Blank(service) ?? throw new ToolInputException("service is required");
        if (name.Trim('.').Length == 0 || name.Any(c => c is '/' or '\\' or '?' or '#' or '%' || char.IsControl(c))) {
            throw new ToolInputException("service must be a Windows service name");
        }
        var verb = Blank(action)?.ToLowerInvariant();
        if (verb is not ("start" or "stop" or "restart")) {
            throw new ToolInputException("action must be start, stop or restart");
        }
        return new WritePlan("POST", $"/services/{id}/{Uri.EscapeDataString(name)}/", id, $"{verb} service {name} on agent {id}") {
            Body = new { sv_action = verb },
            ReadBack = (client, ct) => WriteReadBack.ServiceAsync(client, id, name, verb, ct)
        };
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Ask an agent to scan for Windows updates now. The client asks the user to approve, then it runs; a client that can't ask gets a preview and a confirmation_token instead.")]
    public static Task<string> TrmmScanUpdates(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        ApiPolicy policy,
        [Description("Agent id")] string agent_id,
        [Description("Only after a preview: true, with its confirmation_token, to do it")] bool confirm = false,
        [Description("With confirm=true: the confirmation_token from this action's preview")] string? confirmation_token = null,
        RequestContext<CallToolRequestParams>? context = null,
        ApiConfirmationTokens? tokens = null,
        CancellationToken cancellationToken = default) =>
        RunActionAsync(clientFactory, httpContextAccessor, appConfig, policy, context, tokens, confirm, confirmation_token,
            ScanUpdatesPlan(agent_id), cancellationToken);

    internal static WritePlan ScanUpdatesPlan(string agent_id) {
        var id = AgentId(agent_id);
        return new WritePlan("POST", $"/winupdate/{id}/scan/", id, $"scan agent {id} for Windows updates");
    }

    [McpServerTool(ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description("Install the approved Windows updates on an agent now (may reboot it, depending on its patch policy). The client asks the user to approve, then it runs; a client that can't ask gets a preview and a confirmation_token instead.")]
    public static Task<string> TrmmInstallUpdates(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        ApiPolicy policy,
        [Description("Agent id")] string agent_id,
        [Description("Only after a preview: true, with its confirmation_token, to do it")] bool confirm = false,
        [Description("With confirm=true: the confirmation_token from this action's preview")] string? confirmation_token = null,
        RequestContext<CallToolRequestParams>? context = null,
        ApiConfirmationTokens? tokens = null,
        CancellationToken cancellationToken = default) =>
        RunActionAsync(clientFactory, httpContextAccessor, appConfig, policy, context, tokens, confirm, confirmation_token,
            InstallUpdatesPlan(agent_id), cancellationToken);

    internal static WritePlan InstallUpdatesPlan(string agent_id) {
        var id = AgentId(agent_id);
        return new WritePlan("POST", $"/winupdate/{id}/install/", id, $"install approved Windows updates on agent {id}");
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Recover an agent's connection: restart the Mesh Central agent (mode=mesh) or the Tactical RMM agent service (mode=tacagent). The client asks the user to approve, then it runs; a client that can't ask gets a preview and a confirmation_token instead.")]
    public static Task<string> TrmmRecoverAgent(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        ApiPolicy policy,
        [Description("Agent id")] string agent_id,
        [Description("mesh or tacagent")] string mode,
        [Description("Only after a preview: true, with its confirmation_token, to do it")] bool confirm = false,
        [Description("With confirm=true: the confirmation_token from this action's preview")] string? confirmation_token = null,
        RequestContext<CallToolRequestParams>? context = null,
        ApiConfirmationTokens? tokens = null,
        CancellationToken cancellationToken = default) =>
        RunActionAsync(clientFactory, httpContextAccessor, appConfig, policy, context, tokens, confirm, confirmation_token,
            RecoverPlan(agent_id, mode), cancellationToken);

    internal static WritePlan RecoverPlan(string agent_id, string mode) {
        var id = AgentId(agent_id);
        var m = Blank(mode)?.ToLowerInvariant();
        if (m is not ("mesh" or "tacagent")) {
            throw new ToolInputException("mode must be mesh or tacagent");
        }
        return new WritePlan("POST", $"/agents/{id}/recover/", id, $"recover the {m} service on agent {id}") { Body = new { mode = m } };
    }

    /// <summary>Asks the user, and accepts an approval carried back by the client only for the request it was given for.</summary>
    private static async Task<ElicitationOutcome> AskAsync(
        RequestContext<CallToolRequestParams>? context, ApiConfirmationTokens? tokens, ApiConfirmationBinding binding, string message,
        CancellationToken cancellationToken) {
        if (tokens is null) {
            return McpInteractions.CanAsk(context?.Server) ? ElicitationOutcome.Failed : ElicitationOutcome.Unsupported;
        }
        var outcome = await McpInteractions.TryConfirmAsync(context, message, () => tokens.Issue(binding).Token, cancellationToken).ConfigureAwait(false);
        if (outcome == ElicitationOutcome.Confirmed && McpInteractions.ApprovalToken(context) is { } approval
            && await tokens.RedeemAsync(approval, binding, cancellationToken).ConfigureAwait(false) is not ApiConfirmationResult.Valid and var refused) {
            throw new ToolInputException($"{TokenProblem(refused)} Nothing ran; call again to ask the user once more.");
        }
        return outcome;
    }

    private static Task<string> RunActionAsync(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        ApiPolicy policy,
        RequestContext<CallToolRequestParams>? context,
        ApiConfirmationTokens? tokens,
        bool confirm,
        string? confirmationToken,
        WritePlan plan,
        CancellationToken cancellationToken) {
        if (policy.OperatorDenial(plan.Method, plan.Path.TrimEnd('/')) is { } denial) {
            throw new ToolInputException($"not allowed: {denial}");
        }
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var target = await DescribeTargetAsync(client, plan, cancellationToken).ConfigureAwait(false);

            // Ask the user whenever the client can, so confirm=true from the model never approves an action on its own.
            var binding = ApiConfirmationBinding.For(plan.Method, plan.Path, JsonSerializer.SerializeToNode(plan.Body), client.SessionId);
            var outcome = await AskAsync(context, tokens, binding, $"Tactical RMM: {target}?", cancellationToken).ConfigureAwait(false);
            var tokenRun = outcome == ElicitationOutcome.Unsupported && !policy.Options.RequireHumanConfirmation && tokens is not null;
            var redeemed = tokenRun && confirm && confirmationToken is { Length: > 0 }
                ? await tokens!.RedeemAsync(confirmationToken, binding, cancellationToken).ConfigureAwait(false)
                : (ApiConfirmationResult?)null;
            if (outcome != ElicitationOutcome.Confirmed && redeemed != ApiConfirmationResult.Valid) {
                // A token is only handed out with a preview, so confirm=true alone can't skip showing the action.
                var issued = tokenRun ? tokens!.Issue(binding) : default;
                return ToJson(new {
                    dry_run = true,
                    action = target,
                    request = $"{plan.Method} {plan.Path}",
                    body = plan.Body,
                    confirmation_token = tokenRun ? issued.Token : null,
                    expires_at = tokenRun ? issued.ExpiresAt.ToString("O", CultureInfo.InvariantCulture) : null,
                    next_step = outcome == ElicitationOutcome.Declined ? "The user declined. Nothing ran."
                        : outcome == ElicitationOutcome.Failed ? PromptFailed
                        : policy.Options.RequireHumanConfirmation || tokens is null ? NoHumanConfirmation
                        : redeemed is { } failed ? $"{TokenProblem(failed)} {ConfirmHint}"
                        : ConfirmHint
                });
            }
            return await ExecutePlanAsync(client, plan, target, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    /// <summary>The plan's summary with the agent's hostname, so a person can recognise the target.</summary>
    internal static async Task<string> DescribeTargetAsync(TacticalRmmClient client, WritePlan plan, CancellationToken cancellationToken) {
        if (plan.AgentId is null) {
            return plan.Summary;
        }
        var agent = await client.GetCachedAsync<JsonElement>(TacticalRmmCacheTier.Entity, $"/agents/{plan.AgentId}/", null,
            [TacticalRmmCacheTags.Agent(plan.AgentId)], cancellationToken).ConfigureAwait(false);
        return Str(agent, "hostname") is { } hostname ? $"{plan.Summary} ({hostname})" : plan.Summary;
    }

    /// <summary>Runs an approved plan. Callers must have checked policy and obtained the user's approval.</summary>
    internal static async Task<string> ExecutePlanAsync(TacticalRmmClient client, WritePlan plan, string target, CancellationToken cancellationToken) {
        if (plan.Execute is { } custom) {
            return await custom(client, cancellationToken).ConfigureAwait(false);
        }
        if (plan.RequestTimeout is { } wait) {
            client.RequestTimeout = wait;
        }
        var result = plan.Method switch {
            "PATCH" => await client.PatchAsync<JsonElement>(plan.Path, plan.Body, cancellationToken: cancellationToken).ConfigureAwait(false),
            _ => await client.PostAsync<JsonElement>(plan.Path, plan.Body, cancellationToken: cancellationToken).ConfigureAwait(false)
        };
        if (plan.AgentId is not null) {
            await client.InvalidateCacheAsync([TacticalRmmCacheTags.Agent(plan.AgentId)], cancellationToken).ConfigureAwait(false);
        }
        var extra = new System.Text.Json.Nodes.JsonObject { ["executed"] = true, ["action"] = target };
        if (plan.ReadBack is not null) {
            extra["read_back"] = await plan.ReadBack(client, cancellationToken).ConfigureAwait(false);
        }
        return RenderData(result, extra: extra);
    }

    private static int AgentWait(int timeout, McpToolLimits? limits) {
        var max = (limits ?? McpToolLimits.Default).MaxAgentWaitSeconds;
        return timeout >= 5 && timeout <= max
            ? timeout
            : throw new ToolInputException(string.Create(CultureInfo.InvariantCulture,
                $"timeout must be 5-{max} seconds: a tool call may run for {max + McpToolLimits.AgentWaitMarginSeconds} s ({McpToolLimits.CallTimeoutEnv}, at most {McpToolLimits.MaxCallTimeoutSeconds})"));
    }

    // Tactical RMM waits the agent's timeout plus a couple of seconds for NATS before it answers.
    private static TimeSpan AgentRequestTimeout(int seconds) => TimeSpan.FromSeconds(seconds + McpToolLimits.AgentWaitMarginSeconds - 5);
}
