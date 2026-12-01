using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using PWE.Core.Application.Paths;
using PWE.Core.Domain;

namespace PWE.Core.Application.Deployment;

/// <summary>Input validation for deployment targets and share-relative destinations (design section 3).</summary>
public static class DeploymentRules
{
    private static readonly WindowsPathRules Paths = new();
    private static readonly Regex Ipv4Shape = new(@"^\d{1,3}(\.\d{1,3}){3}$", RegexOptions.CultureInvariant);
    private static readonly Regex HostLabel = new(@"^[A-Za-z0-9_](?:[A-Za-z0-9_-]{0,61}[A-Za-z0-9_])?$", RegexOptions.CultureInvariant);

    /// <summary>Accepts IPv4, IPv6 or a NetBIOS/DNS host name and returns it trimmed (IPv6 without brackets).</summary>
    public static Result<string> ValidateHost(string? host)
    {
        var value = (host ?? "").Trim();
        if (value.StartsWith('[') && value.EndsWith(']')) value = value[1..^1];
        if (value.Length is 0 or > 253 || value.Any(char.IsWhiteSpace) || value.IndexOfAny(['\\', '/', '@', '?', '#']) >= 0)
            return BadHost();
        if (Ipv4Shape.IsMatch(value))
            return IPAddress.TryParse(value, out var v4) && v4.AddressFamily == AddressFamily.InterNetwork && value.Split('.').All(p => int.Parse(p) <= 255 && (p.Length == 1 || p[0] != '0'))
                ? Result<string>.Success(value) : BadHost();
        if (value.Contains(':'))
            return IPAddress.TryParse(value, out var v6) && v6.AddressFamily == AddressFamily.InterNetworkV6 ? Result<string>.Success(value) : BadHost();
        var labels = value.TrimEnd('.').Split('.');
        // An all-numeric dotted name that is not a valid IPv4 address is a typo, not a host name.
        if (labels.All(l => l.All(char.IsAsciiDigit))) return BadHost();
        return labels.All(HostLabel.IsMatch) ? Result<string>.Success(value.TrimEnd('.')) : BadHost();
    }

    /// <summary>Parses "share\sub\path" ('/' accepted). Rejects drive letters, UNC prefixes, '.', '..' and invalid names.</summary>
    public static Result<DeployDestination> ValidateDestination(string? destination)
    {
        var value = (destination ?? "").Trim().Replace('/', '\\').TrimEnd('\\');
        if (value.Length == 0 || value.StartsWith('\\') || value.Contains(':'))
            return BadDestination("대상 경로는 '공유이름\\하위경로' 형식으로 입력하세요.");
        var segments = value.Split('\\');
        if (segments.Any(s => !Paths.ValidateLeafName(s).IsSuccess))
            return BadDestination("대상 경로에 쓸 수 없는 이름이나 빈 구간이 있습니다.");
        return Result<DeployDestination>.Success(new(segments[0], string.Join('\\', segments.Skip(1))));
    }

    /// <summary>Host form usable inside a UNC path; IPv6 uses the ipv6-literal.net name Windows expects.</summary>
    public static string UncHost(string validatedHost)
    {
        if (!validatedHost.Contains(':')) return validatedHost;
        return validatedHost.Replace(':', '-').Replace('%', 's') + ".ipv6-literal.net";
    }

    public static string ShareUnc(string validatedHost, DeployDestination destination) => @"\\" + UncHost(validatedHost) + "\\" + destination.Share;

    public static string DestinationUnc(string validatedHost, DeployDestination destination) =>
        destination.SubPath.Length == 0 ? ShareUnc(validatedHost, destination) : ShareUnc(validatedHost, destination) + "\\" + destination.SubPath;

    /// <summary>The destination a target deploys to: its override when set, otherwise the profile destination.</summary>
    public static Result<DeployDestination> DestinationFor(DeployProfile profile, DeployTarget target) =>
        ValidateDestination(string.IsNullOrWhiteSpace(target.DestinationOverride) ? profile.DestinationPath : target.DestinationOverride);

    public static int ClampParallelTargets(int value) => Math.Clamp(value, 1, DeployOptions.MaxParallelTargetsLimit);

    private static Result<string> BadHost() => Result<string>.Failure(new(ErrorCode.InvalidPath, "IP 주소나 호스트 이름 형식이 아닙니다."));
    private static Result<DeployDestination> BadDestination(string message) => Result<DeployDestination>.Failure(new(ErrorCode.InvalidPath, message));
}
