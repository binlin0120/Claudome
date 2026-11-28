namespace ClaudeSetup;

public sealed record HostTunWarning(bool IsProminent, string Title, string Message);

public static class HostTunAdvisory
{
    public const string ProminentTimeoutCopy =
        "检测到宿主 TUN，当前节点连接超时，可能受宿主路由影响。可临时关闭 TUN 对比，或为 Claudome 网关/当前节点设置合适的直连规则。虚拟机隔离由 Claudome 自身策略提供，请保持隔离策略启用。";

    public static HostTunWarning? Build(HostNetworkContext hostNet, bool hasConnectionTimeoutOrFailure)
    {
        if (!hostNet.HostTunnelDetected) return null;
        var adapters = hostNet.TunnelAdapterNames.Length > 0 ? string.Join("、", hostNet.TunnelAdapterNames) : "虚拟网卡";
        if (hasConnectionTimeoutOrFailure)
        {
            return new HostTunWarning(
                IsProminent: true,
                Title: $"检测到宿主 TUN（{adapters}）与当前连接异常",
                Message: ProminentTimeoutCopy);
        }
        return new HostTunWarning(
            IsProminent: false,
            Title: $"宿主机存在虚拟路由 / TUN（{adapters}）",
            Message: $"当前连接正常；网关 TCP 仍随当前宿主路由。若后续遇到连接超时，可临时关闭宿主 TUN 对比，或为 Claudome 网关/节点配置合适直连规则（虚拟机隔离由 Claudome 自身策略提供）。");
    }
}
