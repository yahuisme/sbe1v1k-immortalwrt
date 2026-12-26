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
        var good = (Link.Boot, 16, DuplicateAddressDetectionState.Preferred);
        check(Link.CheckAddress(OperationalStatus.Down, true, []), "defer absent offline address");
        check(!Link.CheckAddress(OperationalStatus.Up, false, [good]), "online address verified");
        void Refuse(Action action, string reason)
        {
            try { action(); throw new Exception("accepted " + reason); }
            catch (IOException) { check(true, reason); }
        }
        Refuse(() => Link.CheckAddress(OperationalStatus.Down, false, []), "cannot send with unverified address");
        Refuse(() => Link.CheckAddress(OperationalStatus.Up, true, []), "cannot defer while online");
        Refuse(() => Link.CheckAddress(OperationalStatus.Down, true, [(Link.Peer, 16, good.Item3)]), "wrong offline IP");
        Refuse(() => Link.CheckAddress(OperationalStatus.Down, true, [(Link.Boot, 24, good.Item3)]), "wrong offline mask");
        Refuse(() => Link.CheckAddress(OperationalStatus.Up, false, [good, good]), "extra address");
        Refuse(() => Link.CheckAddress(OperationalStatus.Up, false,
            [(Link.Boot, 16, DuplicateAddressDetectionState.Duplicate)]), "duplicate address");
    }
}
