using System.IO.Pipes;
using System.Net.NetworkInformation;
using Assistant;

internal static class LeaseChecks
{
    // No UAC, netsh invocation or real adapter. Use paired local Windows pipes.
    public static async Task Run(Action<bool, string> check)
    {
        var link = new Link("adapter", 7, "Ethernet", "001122334455");
        check(link.SameAdapter(link with { Label = "直连" }) &&
            !link.SameAdapter(link with { Id = "other" }) && !link.SameAdapter(link with { Index = 8 }) &&
            !link.SameAdapter(link with { Mac = "001122334456" }), "adapter identity survives only a rename");
        var manual = new Link.IPv4(Link.Boot, 16, System.Net.NetworkInformation.DuplicateAddressDetectionState.Preferred,
            System.Net.NetworkInformation.PrefixOrigin.Manual, System.Net.NetworkInformation.SuffixOrigin.Manual);
        check(AdapterLease.SimpleDhcp(true, []) && !AdapterLease.SimpleDhcp(false, []) &&
            !AdapterLease.SimpleDhcp(true, [manual]), "never replace static IPv4");
        var local = manual with { Address = System.Net.IPAddress.Parse("169.254.31.42"),
            Prefix = System.Net.NetworkInformation.PrefixOrigin.WellKnown,
            Suffix = System.Net.NetworkInformation.SuffixOrigin.Random };
        check(AdapterLease.SimpleDhcp(true, [local], true) && !AdapterLease.SimpleDhcp(true, [local]) &&
            !AdapterLease.SimpleDhcp(false, [local], true) && !AdapterLease.SimpleDhcp(true, [local, manual], true) &&
            !AdapterLease.SimpleDhcp(true, [local with { Address = Link.Peer }], true) &&
            !AdapterLease.SimpleDhcp(true, [manual with { Address = local.Address }], true),
            "accept only confirmed automatic link-local IPv4");
        // Get-NetIPAddress reports this Windows APIPA suffix as "Link".
        var cached = local with { Suffix = SuffixOrigin.LinkLayerAddress,
            State = DuplicateAddressDetectionState.Tentative };
        check(AdapterLease.SimpleDhcp(true, [cached], true) &&
            !AdapterLease.SimpleDhcp(true, [cached]) && !AdapterLease.SimpleDhcp(false, [cached], true) &&
            !AdapterLease.SimpleDhcp(true, [cached, manual], true) &&
            !AdapterLease.SimpleDhcp(true, [cached with { Prefix = PrefixOrigin.Manual }], true) &&
            !AdapterLease.SimpleDhcp(true, [cached with { Suffix = SuffixOrigin.Manual }], true) &&
            !AdapterLease.SimpleDhcp(true, [cached with { PrefixLength = 24 }], true) &&
            !AdapterLease.SimpleDhcp(true, [cached with { Address = Link.Peer }], true),
            "recognize confirmed Windows Link APIPA only");
        var stale = cached with { Prefix = PrefixOrigin.Dhcp, Suffix = SuffixOrigin.OriginDhcp,
            Address = Link.Peer };
        foreach (bool flag in new[] { false, true })
        {
            foreach (Link.IPv4[] snapshot in new Link.IPv4[][] { [], [cached], [stale] })
            {
                check(AdapterLease.AfterChange(true, flag, snapshot, true, false) == AdapterLease.State.Offline,
                    "a cached DHCP flag never authorizes restore");
                check((AdapterLease.AfterChange(true, flag, snapshot, true, true) == AdapterLease.State.Dhcp) == flag,
                    "after restore require DHCP but not a lease or link");
            }
        }
        check(AdapterLease.AfterChange(true, true, [], false, true) == AdapterLease.State.Dhcp &&
            AdapterLease.AfterChange(true, true, [manual], false, true) != AdapterLease.State.Dhcp &&
            AdapterLease.AfterChange(true, true, [cached], false, true) != AdapterLease.State.Dhcp,
            "verify the temporary address is gone and reject unconfirmed APIPA");
        foreach (Link.IPv4[] invalid in new Link.IPv4[][] { [manual, cached], [manual with { PrefixLength = 24 }],
            [manual with { Address = local.Address }], [cached with { PrefixLength = 24 }],
            [manual with { Address = Link.Peer }], [stale with { Address = Link.Boot }] })
            check(AdapterLease.AfterChange(true, true, invalid, false, true) == AdapterLease.State.Other,
                "conflicting address cannot confirm restoration");
        check(AdapterLease.AfterChange(true, false, [manual], false, false) == AdapterLease.State.Temporary &&
            AdapterLease.AfterChange(false, true, [], false, false) == AdapterLease.State.Dhcp &&
            AdapterLease.AfterChange(false, true, [stale], false, false) == AdapterLease.State.Dhcp &&
            AdapterLease.AfterChange(false, false, [stale], false, false) != AdapterLease.State.Dhcp,
            "exact ownership and restored DHCP remain distinct");
        check(AdapterLease.Owned([manual]) && !AdapterLease.Owned([]) && !AdapterLease.Owned([manual, manual]) &&
            !AdapterLease.Owned([manual with { PrefixLength = 24 }]) &&
            !AdapterLease.Owned([manual with { Address = Link.Peer }]), "restore only the temporary address");
        check(AdapterLease.RestoreAllowed(false, false, false, false) &&
            AdapterLease.RestoreAllowed(true, true, true, false) &&
            !AdapterLease.RestoreAllowed(true, true, false, false) &&
            !AdapterLease.RestoreAllowed(true, false, true, false) &&
            !AdapterLease.RestoreAllowed(true, true, true, true), "preserve failed and ambiguous writes");
        foreach (var final in new[] { AdapterLease.State.Dhcp, AdapterLease.State.Temporary, AdapterLease.State.Other })
        {
            int reads = 0;
            var result = await AdapterLease.WaitForRestore(AdapterLease.AfterChange(true, true, [stale], false, false),
                () => ++reads < 24 ? AdapterLease.State.Offline : final, () => Task.CompletedTask);
            check(reads == 24 && result == final, "link reappears after reboot");
            result = await AdapterLease.WaitForRestore(final, () => throw new InvalidOperationException(),
                () => throw new InvalidOperationException());
            check(result == final, "never retry a changed or verified configuration");
        }
        int offlineReads = 0;
        var hidden = await AdapterLease.WaitForRestore(AdapterLease.State.Offline,
            () => { offlineReads++; return AdapterLease.State.Offline; }, () => Task.CompletedTask);
        check(offlineReads == 32 && hidden == AdapterLease.State.Offline, "unseen address never authorizes restore");
        foreach (string mode in new[] { "restore", "keep", "disconnect", "wrong owner", "bad start", "refuse", "changed", "bad command" })
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            string name = Guid.NewGuid().ToString("N");
            using var parent = AdapterLease.Listen(name);
            using var worker = AdapterLease.Connect(name);
            var connected = parent.WaitForConnectionAsync(timeout.Token);
            await worker.ConnectAsync(timeout.Token);
            await connected;
            int pid = Environment.ProcessId;
            check(AdapterLease.IsWorker(parent, pid) && !AdapterLease.IsWorker(parent, pid + 1), "bound child PID");
            var writes = new List<bool>();
            var action = AdapterLease.Serve(worker, mode == "wrong owner" ? pid + 1 : pid, dhcp =>
            {
                if (mode == "refuse" || dhcp && mode == "changed") throw new IOException("refused");
                writes.Add(dhcp);
                return Task.CompletedTask;
            }, timeout.Token);
            if (mode != "wrong owner")
            {
                await parent.WriteAsync(new byte[] { mode == "bad start" ? (byte)0 : AdapterLease.Start }, timeout.Token);
                if (mode is not ("refuse" or "bad start"))
                {
                    await AdapterLease.ExpectReady(parent, timeout.Token);
                    if (mode == "disconnect") parent.Dispose();
                    else await parent.WriteAsync(new byte[] { mode switch {
                        "keep" => AdapterLease.Keep, "bad command" => (byte)255, _ => AdapterLease.Restore } }, timeout.Token);
                }
            }
            bool ok = await action;
            bool[] expected = mode switch { "wrong owner" or "bad start" or "refuse" => [], "restore" => [false,true], _ => [false] };
            check(ok == (mode is "restore" or "keep") && writes.SequenceEqual(expected), "temporary IPv4: " + mode);
        }
    }
}
