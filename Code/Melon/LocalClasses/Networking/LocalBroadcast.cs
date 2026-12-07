using System.Net;
using Makaretu.Dns;
using Serilog;

namespace Melon.LocalClasses.Networking;

/// <summary>
/// Advertises Melon on the local network with mDNS / DNS-SD, so apps on the same Wi-Fi find it without typing an address.
/// The service type is always _melon._tcp (that's what apps look for); the instance name is what people see, and is what
/// tells two Melon servers on one network apart.
/// </summary>
public static class LocalBroadcast
{
    public const string ServiceType = "_melon._tcp";
    private static readonly object Gate = new();
    private static MulticastService? mdns;
    private static ServiceDiscovery? discovery;
    private static ServiceProfile? profile;
    private static int port;
    private static Timer? partyTimer;
    private static readonly List<ServiceProfile> partyProfiles = new();
    private static string partyKey = "";
    public const string PartyType = "_melonparty._tcp";
    public static string? Problem { get; private set; }

    public static string DefaultName => "Melon on " + Environment.MachineName;
    public static string NameFor(string configured) => string.IsNullOrWhiteSpace(configured) ? DefaultName : configured.Trim();

    /// <summary>Starts (or restarts with new details) the advertisement. TXT: id, fp, https and http ports, version.</summary>
    public static void Start(string name, int httpsPort, int httpPort, string serverId, string? fingerprint)
    {
        lock (Gate)
        {
            StopLocked();
            try
            {
                mdns = new MulticastService();
                discovery = new ServiceDiscovery(mdns);
                // Only real home-network addresses, so apps don't try virtual adapters (WSL, Hyper-V, VPNs) first.
                var lan = NetAddresses.LanIPv4();
                profile = lan.Length > 0
                    ? new ServiceProfile(new DomainName(Escape(name)), new DomainName(ServiceType), (ushort)httpsPort, lan)
                    : new ServiceProfile(new DomainName(Escape(name)), new DomainName(ServiceType), (ushort)httpsPort);
                profile.AddProperty("v", "1");
                profile.AddProperty("id", serverId);
                profile.AddProperty("https", httpsPort.ToString());
                if (httpPort > 0) profile.AddProperty("http", httpPort.ToString());
                if (fingerprint != null) profile.AddProperty("fp", fingerprint);
                profile.AddProperty("ver", StateManager.Version ?? "");
                discovery.Advertise(profile);
                mdns.Start();
                discovery.Announce(profile);
                port = httpsPort;
                partyKey = "";
                partyTimer = new Timer(_ => RefreshParties(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15));
                Problem = null;
                Log.Information("Broadcasting \"{Name}\" on the local network ({Type})", name, ServiceType);
            }
            catch (Exception ex)
            {
                Problem = "Melon couldn't broadcast on the local network: " + ex.Message;
                Log.Warning("Local network broadcast unavailable: {Message}", ex.Message);
                StopLocked();
            }
        }
    }

    public static void Stop() { lock (Gate) StopLocked(); }

    /// <summary>
    /// Listening Parties shown to people nearby, advertised as <c>_melonparty._tcp</c> on the server's behalf (the same
    /// records Watermelon and Galia send from devices in a party), so a party whose devices can't broadcast (Windows'
    /// own mDNS, a phone that's asleep) is still found on this network. TXT: v=1, pid, n, h, m, s, a, link in l0, l1, …
    /// </summary>
    private static void RefreshParties()
    {
        try
        {
            var parties = PartyManager.LocalBroadcasts();
            var key = string.Join("\n", parties.Select(x => string.Join("|", x.Id, x.Name, x.Host, x.Members, x.Song, x.Artists, x.Link)));
            lock (Gate)
            {
                if (discovery == null || mdns == null || key == partyKey) return;
                partyKey = key;
                foreach (var old in partyProfiles) { try { discovery.Unadvertise(old); } catch (Exception) { } }
                partyProfiles.Clear();
                var lan = NetAddresses.LanIPv4();
                foreach (var x in parties)
                {
                    var name = Escape($"{x.Host}'s party ({x.Id[^4..]})");
                    var prof = lan.Length > 0
                        ? new ServiceProfile(new DomainName(name), new DomainName(PartyType), (ushort)port, lan)
                        : new ServiceProfile(new DomainName(name), new DomainName(PartyType), (ushort)port);
                    prof.AddProperty("v", "1");
                    prof.AddProperty("pid", x.Id);
                    prof.AddProperty("n", Clip(x.Name, 60));
                    prof.AddProperty("h", Clip(x.Host, 40));
                    prof.AddProperty("m", x.Members.ToString());
                    prof.AddProperty("s", Clip(x.Song ?? "", 60));
                    prof.AddProperty("a", Clip(x.Artists ?? "", 60));
                    for (int i = 0; i * 200 < x.Link.Length && i < 16; i++) prof.AddProperty("l" + i, x.Link.Substring(i * 200, Math.Min(200, x.Link.Length - i * 200)));
                    discovery.Advertise(prof);
                    discovery.Announce(prof);
                    partyProfiles.Add(prof);
                }
            }
        }
        catch (Exception ex) { Log.Debug("Party broadcast refresh failed: {Message}", ex.Message); }
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max];

    private static void StopLocked()
    {
        try { partyTimer?.Dispose(); } catch (Exception) { }
        partyTimer = null;
        if (discovery != null) foreach (var old in partyProfiles) { try { discovery.Unadvertise(old); } catch (Exception) { } }
        partyProfiles.Clear(); partyKey = "";
        try { if (discovery != null && profile != null) discovery.Unadvertise(profile); } catch (Exception) { }
        try { discovery?.Dispose(); } catch (Exception) { }
        try { mdns?.Stop(); mdns?.Dispose(); } catch (Exception) { }
        discovery = null; mdns = null; profile = null;
    }

    /// <summary>Instance names are one DNS label: dots would split it.</summary>
    private static string Escape(string name) => name.Replace(".", " ").Trim() is { Length: > 0 } n ? n[..Math.Min(n.Length, 63)] : "Melon";
}
