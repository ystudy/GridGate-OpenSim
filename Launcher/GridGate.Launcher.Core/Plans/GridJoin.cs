using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using GridGate.Launcher.Core.Ini;
using GridGate.Launcher.Core.Money;
using GridGate.Launcher.Core.Settings;

namespace GridGate.Launcher.Core.Plans;

/// <summary>
/// An owner-readable reason a Grid Asset Server could not be joined; the message is shown as is. <paramref name="noAnswer"/>
/// is true when nothing answered at the address (refused, unreachable or timed out), false when something answered but
/// isn't a Grid Asset Server this computer can join.
/// </summary>
public sealed class GridJoinException(string message, bool noAnswer = false) : Exception(message)
{
    /// <summary>True when nothing answered at the address: the Grid Asset Server may simply be off.</summary>
    public bool NoAnswer { get; } = noAnswer;
}

/// <summary>The grid information keys a Grid Asset Server publishes through Robust's get_grid_info.</summary>
public static class GridInfoKeys
{
    public const string Version = "gridgate_version";
    public const string PrivatePort = "gridgate_private_port";
    public const string Hypergrid = "gridgate_hypergrid";
    public const string RegionPorts = "gridgate_region_ports";
    public const string Plan = "gridgate_plan";

    /// <summary>The grid's money mode, in lower case (money plan 3): what a Region Server's regions follow.</summary>
    public const string Money = "gridgate_money";

    /// <summary>The money service's port, while GridGate coins are on.</summary>
    public const string MoneyPort = "gridgate_money_port";

    /// <summary>The money certificate's fingerprint, which a Region Server pins to pair, while GridGate coins are on.</summary>
    public const string MoneyFingerprint = "gridgate_money_fingerprint";

    /// <summary>The launcher's web port, where a Region Server's regions ask the grid's search (search plan 2).</summary>
    public const string WebPort = "gridgate_web_port";
}

/// <summary>What the owner typed for the Grid Asset Server's address, as a host and the grid service's public port.</summary>
public static class JoinAddress
{
    /// <summary>The grid service's public port unless the address names another.</summary>
    public const int DefaultPort = 8002;

    private const string NoAddress = "Type the Grid Asset Server's address, like 192.168.1.5 or grid.example.org.";

    /// <summary>
    /// The host and port in <paramref name="typed"/> (a name or IPv4 address, optionally with <c>:port</c> or an
    /// <c>http://</c> start and a closing slash), or null with an owner-readable <paramref name="error"/>.
    /// </summary>
    public static (string Host, int Port)? Parse(string? typed, out string? error)
    {
        var parsed = Split(typed, DefaultPort, NoAddress,
            "Type just the address, like 192.168.1.5 or grid.example.org.",
            "The port after the colon must be a number from 1 to 65535. The grid service's port is usually 8002.", out error);
        return parsed is { } p ? (p.Host, p.Port) : null;
    }

    /// <summary>
    /// Splits <paramref name="typed"/> into scheme (<c>http</c> unless <c>https://</c> was typed), host and port. Any other
    /// <c>scheme://</c> gives <paramref name="schemeError"/>. Shared with <see cref="OtherGridAddress"/>, which words its
    /// errors for the other grid.
    /// </summary>
    internal static (string Scheme, string Host, int Port)? Split(
        string? typed, int defaultPort, string noAddress, string schemeError, string portError, out string? error)
    {
        error = null;
        var text = (typed ?? "").Trim();
        var scheme = "http";
        foreach (var s in new[] { "http", "https" })
            if (text.StartsWith(s + "://", StringComparison.OrdinalIgnoreCase)) { scheme = s; text = text[(s.Length + 3)..]; break; }
        if (text.Contains("://"))
        {
            error = schemeError;
            return null;
        }
        text = text.TrimEnd('/');

        var host = text;
        var port = defaultPort;
        var colon = text.LastIndexOf(':');
        if (colon >= 0)
        {
            host = text[..colon];
            if (!int.TryParse(text[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)
            {
                error = portError;
                return null;
            }
        }
        if (host.Length == 0)
        {
            error = noAddress;
            return null;
        }
        if (SettingsValidator.HostnameError(host) is { } hostError)
        {
            error = hostError;
            return null;
        }
        return (scheme, host, port);
    }
}

/// <summary>Reads a Grid Asset Server's grid information into the join settings.</summary>
public static class GridJoin
{
    /// <summary>
    /// The join settings for the grid service at <paramref name="host"/>:<paramref name="publicPort"/> whose get_grid_info
    /// answer is <paramref name="gridInfoXml"/>. Throws <see cref="GridJoinException"/> when the answer is not grid
    /// information, is not from a GridGate install, or is from a plan other than a Grid Asset Server.
    /// </summary>
    public static JoinedGrid Parse(string host, int publicPort, string gridInfoXml)
    {
        XElement? info;
        try
        {
            info = XDocument.Parse(gridInfoXml).Root;
        }
        catch (XmlException)
        {
            info = null;
        }
        if (info is null || info.Name.LocalName != "gridinfo")
            throw new GridJoinException($"{host}:{publicPort} answered, but it didn't answer like a grid. Check the address and the port.");

        string? Get(string key) => info.Element(key)?.Value.Trim();

        var grid = PlanCatalog.Get(OwnerPlan.GridAsset);
        var plan = Get(GridInfoKeys.Plan);
        string[] required = [GridInfoKeys.Version, GridInfoKeys.PrivatePort, GridInfoKeys.Hypergrid];
        if (plan is null || required.Any(k => Get(k) is null))
            throw new GridJoinException($"The grid at {host}:{publicPort} isn't a GridGate Grid Asset Server. A Region Server can only join a {grid.Title}.");

        if (plan != grid.Id)
        {
            var other = PlanCatalog.ById(plan)?.Title;
            throw new GridJoinException(other is null
                ? $"The grid at {host}:{publicPort} isn't a GridGate Grid Asset Server. A Region Server can only join a {grid.Title}."
                : $"The grid at {host}:{publicPort} runs as a {other}. A Region Server can only join a {grid.Title}.");
        }

        var unreadable = new GridJoinException(
            $"The grid at {host}:{publicPort} gave join details this launcher can't read. Both computers should run the same GridGate version.");
        if (!int.TryParse(Get(GridInfoKeys.PrivatePort), NumberStyles.None, CultureInfo.InvariantCulture, out var privatePort)
            || !bool.TryParse(Get(GridInfoKeys.Hypergrid), out var hypergrid))
            throw unreadable;

        int? from = null, to = null;
        var ports = Get(GridInfoKeys.RegionPorts);
        if (!string.IsNullOrEmpty(ports))
        {
            var parts = ports.Split('-');
            if (parts.Length != 2
                || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var a)
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var b))
                throw unreadable;
            (from, to) = (a, b);
        }

        // Plain-HTTP grid information goes into this computer's INIs, which OpenSim reads with ${Section|Key} expansion:
        // a name or address it would read as more than text is dropped (IniSafe; money review 2026-11-15, H-1).
        var gridName = IniSafe.Name(Get("gridname")) ?? host;
        var login = IniSafe.Address(Get("login")) ?? $"http://{host}:{publicPort}/";
        // Money (money plan 3): missing from an older Grid Asset Server (null); a mode this launcher can't read is Off.
        MoneyMode? money = Get(GridInfoKeys.Money) is { } m ? Enum.TryParse<MoneyMode>(m, ignoreCase: true, out var mode) && Enum.IsDefined(mode) ? mode : MoneyMode.Off : null;
        int? moneyPort = int.TryParse(Get(GridInfoKeys.MoneyPort), NumberStyles.None, CultureInfo.InvariantCulture, out var mp) && mp is > 0 and <= 65535 ? mp : null;
        var fingerprint = Get(GridInfoKeys.MoneyFingerprint) is { Length: > 0 } fp && fp.All(char.IsAsciiHexDigit) ? fp : null;
        var economy = IniSafe.Address(Get("economy"));
        // Search (search plan 2): missing from an older Grid Asset Server, and a port this launcher can't read, are null.
        int? webPort = int.TryParse(Get(GridInfoKeys.WebPort), NumberStyles.None, CultureInfo.InvariantCulture, out var wp) && wp is > 0 and <= 65535 ? wp : null;
        return new JoinedGrid(host, publicPort, privatePort, gridName, login, Get(GridInfoKeys.Version)!, hypergrid, from, to,
            money, moneyPort, fingerprint, economy, webPort);
    }
}

/// <summary>Asks a Grid Asset Server how a Region Server joins it.</summary>
public interface IGridJoinClient
{
    /// <summary>Reads the join information at <paramref name="host"/>:<paramref name="port"/>; throws <see cref="GridJoinException"/> with a message for the owner.</summary>
    Task<JoinedGrid> ReadAsync(string host, int port, CancellationToken ct);
}

/// <summary>Reads <c>http://host:port/get_grid_info</c>.</summary>
public sealed class GridJoinClient(HttpClient http) : IGridJoinClient
{
    public async Task<JoinedGrid> ReadAsync(string host, int port, CancellationToken ct)
    {
        string xml;
        try
        {
            using var response = await http.GetAsync($"http://{host}:{port}/get_grid_info", ct);
            response.EnsureSuccessStatusCode();
            xml = await response.Content.ReadAsStringAsync(ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new GridJoinException($"Nothing answered at {host}:{port}. Check the address, and that the Grid Asset Server is running.", noAnswer: true);
        }
        return GridJoin.Parse(host, port, xml);
    }
}
