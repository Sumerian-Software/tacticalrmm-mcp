namespace TacticalRmmMcp.Modules.Authentication.Services;

internal interface IExpiring {
    long Expires { get; }
}
