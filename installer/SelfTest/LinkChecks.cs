using System.Net.NetworkInformation;
using Assistant;

internal static class LinkChecks
{
    public static void Run(Action<bool, string> check)
    {
        var link = new Link("adapter", 7, "Ethernet", "001122334455");
        check(link.SameAdapter(link with { Label = "直连" }) &&
            !link.SameAdapter(link with { Id = "other" }) && !link.SameAdapter(link with { Index = 8 }) &&
            !link.SameAdapter(link with { Mac = "001122334456" }), "adapter identity survives only a rename");
        // Windows can retain adapter gateway records after the default route is gone.
        uint[] rows = new uint[1 + 2 * 14];
        rows[0] = 2;
        rows[5] = 8; // another interface's default
        rows[15 + 4] = 7;
        rows[15 + 1] = 0xffff; // connected network, not a default
        check(!link.HasDefaultRoute(rows), "ignore other interface and non-default prefix");
        rows[15 + 1] = 0;
        check(link.HasDefaultRoute(rows), "refuse even an on-link IPv4 default");
        rows[15 + 3] = 1;
        check(link.HasDefaultRoute(rows), "refuse routed IPv4 default");
        try { link.HasDefaultRoute(rows[..^1]); throw new Exception("accepted truncated routes"); }
        catch (IOException) { check(true, "incomplete routing table"); }
        var good = new Link.IPv4(Link.Boot, 16, DuplicateAddressDetectionState.Preferred,
            PrefixOrigin.Manual, SuffixOrigin.Manual);
        void Refuse(Action action, string reason, string? diagnostic = null)
        {
            try { action(); throw new Exception("accepted " + reason); }
            catch (IOException ex) { check(diagnostic == null || ex.Message.Contains(diagnostic), reason); }
        }
        foreach (bool dhcp in new[] { false, true })
        {
            bool Prepare(params Link.IPv4[] ips) => Link.CheckAddress(OperationalStatus.Down, true, dhcp, ips);
            bool Ready(params Link.IPv4[] ips) => Link.CheckAddress(OperationalStatus.Up, false, dhcp, ips);
            check(Prepare(), "defer absent offline address");
            check(Prepare(good), "even a visible offline address needs a live recheck");
            Refuse(() => Link.CheckAddress(OperationalStatus.Down, false, dhcp, []), "cannot send offline");
            Refuse(() => Link.CheckAddress(OperationalStatus.Down, false, dhcp, [good]), "offline with address");
            Refuse(() => Link.CheckAddress(OperationalStatus.Up, true, dhcp, []), "cannot defer while online");
            var stale = good with { Address = Link.Peer, PrefixLength = 24 };
            check(Prepare(stale) && Prepare(stale, good), "defer stale offline addresses");
            Refuse(() => Ready(stale), "wrong live IP", Link.Peer.ToString());
            Refuse(() => Ready(good with { PrefixLength = 24 }), "wrong live mask", "/24");
            check(!Ready(good), $"manual address verified with adapter DHCP={dhcp}");
            Refuse(() => Ready(good, good), "extra address");
            Refuse(() => Ready(good with { State = DuplicateAddressDetectionState.Duplicate }), "duplicate address");
            Refuse(() => Ready(good with { State = DuplicateAddressDetectionState.Tentative }), "tentative address");
            var lease = good with { Prefix = PrefixOrigin.Dhcp, Suffix = SuffixOrigin.OriginDhcp };
            check(Prepare(lease), "defer stale offline DHCP address");
            Refuse(() => Ready(lease), "lease matching the requested IP", "DHCP");
            Refuse(() => Ready(good with { Suffix = SuffixOrigin.OriginDhcp }), "mixed origin", "DHCP");
            Refuse(() => Ready(good with { Prefix = PrefixOrigin.Other }), "unknown origin");
            check(!Ready(good), "refresh after DHCP to manual");
        }
    }
}
