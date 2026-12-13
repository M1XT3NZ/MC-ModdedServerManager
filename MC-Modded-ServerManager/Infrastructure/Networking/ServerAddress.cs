using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using DnsClient;
using DnsClient.Protocol;

namespace MC_Modded_ServerManager.Infrastructure.Networking;

/// <summary>One DNS record the user adds at their DNS provider.</summary>
/// <param name="Type">CNAME or SRV.</param>
/// <param name="Host">What most provider panels call "Name" or "Host": the part before the domain.</param>
/// <param name="Value">The target, or for SRV the "priority weight port target" summary.</param>
/// <param name="ZoneLine">The same record in zone file format, for panels that import that.</param>
public sealed record DnsRecordPlan(string Type, string Host, string Value, string ZoneLine, string? Note = null);

/// <summary>The address players type and the records that make it work.</summary>
public sealed record ServerAddressPlan(string Domain, string Subdomain, int Port, string PlayerAddress, IReadOnlyList<DnsRecordPlan> Records)
{
    public string FullName => $"{Subdomain}.{Domain}";
    public bool NeedsSrv => Port != DefaultPort;
    public const int DefaultPort = 25565;
}

public sealed record AddressCheckLine(bool Ok, string Text);

public sealed record AddressCheckResult(bool Success, IReadOnlyList<AddressCheckLine> Lines);

/// <summary>
/// Helps give a server an address like "atm10.example.com" on a domain that already points at this machine:
/// works out the DNS records to add (with any provider) and checks that they resolve correctly.
/// </summary>
public static partial class ServerAddress
{
    // SRV fields Minecraft expects; priority and weight only matter with several targets.
    private const int SrvPriority = 0;
    private const int SrvWeight = 5;

    /// <summary>"https://www.Example.com/" → "example.com"; null if it isn't a usable domain.</summary>
    public static string? NormalizeDomain(string? input)
    {
        var text = (input ?? string.Empty).Trim().ToLowerInvariant();
        if (text.Contains("://", StringComparison.Ordinal))
        {
            text = text[(text.IndexOf("://", StringComparison.Ordinal) + 3)..];
        }

        text = text.Split('/', '?', '#')[0].Split(':')[0].Trim('.');
        try
        {
            // Accept internationalised names by storing their ASCII (punycode) form.
            text = new IdnMapping().GetAscii(text);
        }
        catch (ArgumentException)
        {
            return null;
        }

        return text.Contains('.') && text.Split('.').All(IsValidLabel) ? text : null;
    }

    /// <summary>"ATM10 Survival!" → "atm10-survival".</summary>
    public static string SuggestSubdomain(string serverName)
    {
        var builder = new StringBuilder();
        foreach (var ch in serverName.Normalize(NormalizationForm.FormD).ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                builder.Append(ch);
            }
            else if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark && builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        var slug = builder.ToString().Trim('-');
        if (slug.Length > 30)
        {
            slug = slug[..30].TrimEnd('-');
        }

        return slug.Length == 0 ? "mc" : slug;
    }

    public static bool IsValidLabel(string label) => LabelPattern().IsMatch(label);

    public static ServerAddressPlan CreatePlan(string domain, string subdomain, int port)
    {
        var full = $"{subdomain}.{domain}";
        var records = new List<DnsRecordPlan>
        {
            new("CNAME", subdomain, domain, $"{full}. 3600 IN CNAME {domain}.",
                "If your provider has a proxy or CDN switch (an orange cloud), turn it off for this record: Minecraft can't go through it.")
        };

        if (port != ServerAddressPlan.DefaultPort)
        {
            // Lets players type the name without ":port".
            records.Add(new DnsRecordPlan(
                "SRV",
                $"_minecraft._tcp.{subdomain}",
                $"priority {SrvPriority}, weight {SrvWeight}, port {port}, target {domain}",
                $"_minecraft._tcp.{full}. 3600 IN SRV {SrvPriority} {SrvWeight} {port} {domain}.",
                "Some panels ask for Service (_minecraft), Protocol (_tcp) and Name (" + subdomain + ") separately."));
        }

        return new ServerAddressPlan(domain, subdomain, port, full, records);
    }

    /// <summary>
    /// Looks the records up on this PC's DNS servers (no outside service). The domain itself is taken as the
    /// reference: the new name must lead to the same address the domain already points to.
    /// </summary>
    public static async Task<AddressCheckResult> CheckAsync(ServerAddressPlan plan, CancellationToken cancellationToken)
    {
        var lines = new List<AddressCheckLine>();
        var client = new LookupClient(new LookupClientOptions
        {
            UseCache = false,
            Timeout = TimeSpan.FromSeconds(5),
            Retries = 1,
            ThrowDnsErrors = false
        });

        var domainIps = await ResolveAsync(client, plan.Domain, cancellationToken);
        if (domainIps.Count == 0)
        {
            lines.Add(new AddressCheckLine(false, $"{plan.Domain} does not resolve. Check the domain name."));
            return new AddressCheckResult(false, lines);
        }

        var local = LocalAddresses();
        var onThisPc = domainIps.Any(local.Contains);
        lines.Add(new AddressCheckLine(true, onThisPc
            ? $"{plan.Domain} points to {Join(domainIps)}, which is this PC."
            : $"{plan.Domain} points to {Join(domainIps)}. That isn't an address of this PC, which is fine behind a router or NAT as long as port {plan.Port} is forwarded here."));

        var nameIps = await ResolveAsync(client, plan.FullName, cancellationToken);
        var nameOk = nameIps.Count > 0 && nameIps.Overlaps(domainIps);
        lines.Add(new AddressCheckLine(nameOk, nameIps.Count == 0
            ? $"{plan.FullName} was not found yet. Add the CNAME record; new records can take a few minutes to appear."
            : nameOk
                ? $"{plan.FullName} points to the same address."
                : $"{plan.FullName} points to {Join(nameIps)} instead of {Join(domainIps)}. Check the CNAME record, and that any proxy/CDN switch is off."));

        var srvOk = true;
        if (plan.NeedsSrv)
        {
            var srvName = $"_minecraft._tcp.{plan.FullName}";
            var srv = (await client.QueryAsync(srvName, QueryType.SRV, cancellationToken: cancellationToken))
                .Answers.SrvRecords().FirstOrDefault();
            if (srv is null)
            {
                srvOk = false;
                lines.Add(new AddressCheckLine(false, $"No SRV record found at {srvName} yet. Without it players would have to add :{plan.Port}."));
            }
            else
            {
                var target = srv.Target.Value.TrimEnd('.');
                var targetIps = await ResolveAsync(client, target, cancellationToken);
                srvOk = srv.Port == plan.Port && targetIps.Overlaps(domainIps);
                lines.Add(new AddressCheckLine(srvOk, srvOk
                    ? $"SRV record sends players to port {plan.Port}."
                    : srv.Port != plan.Port
                        ? $"The SRV record points to port {srv.Port}, but this server uses port {plan.Port}."
                        : $"The SRV record's target {target} doesn't lead to {Join(domainIps)}. Set the target to {plan.Domain}."));
            }
        }

        var success = nameOk && srvOk;
        if (success)
        {
            lines.Add(new AddressCheckLine(true, $"Players can join with {plan.PlayerAddress}."));
        }

        return new AddressCheckResult(success, lines);
    }

    private static async Task<HashSet<IPAddress>> ResolveAsync(LookupClient client, string name, CancellationToken cancellationToken)
    {
        var addresses = new HashSet<IPAddress>();
        foreach (var type in new[] { QueryType.A, QueryType.AAAA })
        {
            try
            {
                // The resolver follows CNAMEs and returns the final addresses with them.
                var response = await client.QueryAsync(name, type, cancellationToken: cancellationToken);
                foreach (var record in response.Answers.OfType<AddressRecord>())
                {
                    addresses.Add(record.Address);
                }
            }
            catch (DnsResponseException)
            {
                // Treated as "not found".
            }
        }

        return addresses;
    }

    private static HashSet<IPAddress> LocalAddresses()
    {
        var addresses = new HashSet<IPAddress>();
        try
        {
            foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
            {
                foreach (var unicast in networkInterface.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                    {
                        addresses.Add(unicast.Address);
                    }
                }
            }
        }
        catch (NetworkInformationException)
        {
            // Unknown; the check then just reports the domain's address.
        }

        return addresses;
    }

    private static string Join(IEnumerable<IPAddress> addresses) => string.Join(", ", addresses.OrderBy(a => a.AddressFamily).Select(a => a.ToString()));

    [GeneratedRegex("^(?!-)[a-z0-9-]{1,63}(?<!-)$")]
    private static partial Regex LabelPattern();
}
