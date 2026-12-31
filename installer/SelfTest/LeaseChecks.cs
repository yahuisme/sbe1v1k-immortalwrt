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
        check(AdapterLease.SetupReason(1, true, []) == null &&
            AdapterLease.SetupReason(null, true, []) == AdapterLease.Unverified &&
            AdapterLease.SetupReason(0, true, []) == AdapterLease.Unverified &&
            AdapterLease.SetupReason(1, false, []) == AdapterLease.Unverified &&
            AdapterLease.SetupReason(0, false, [manual])?.Zh.Contains("固定 IP") == true &&
            AdapterLease.SetupReason(1, true, [manual])?.Zh.Contains("来源") == true &&
            AdapterLease.SetupReason(1, true, [manual, manual])?.Zh.Contains("多个") == true,
            "require matching stored and runtime DHCP, preserve manual and multiple addresses");
        var local = manual with { Address = System.Net.IPAddress.Parse("169.254.31.42"),
            Prefix = System.Net.NetworkInformation.PrefixOrigin.WellKnown,
            Suffix = System.Net.NetworkInformation.SuffixOrigin.Random };
        // Both automatic suffixes can remain cached after the carrier goes down.
        var cached = local with { Suffix = SuffixOrigin.LinkLayerAddress,
            State = DuplicateAddressDetectionState.Tentative };
        foreach (var automatic in new[] { local, cached })
        {
            check(AdapterLease.SimpleDhcp(true, [automatic]) &&
                !AdapterLease.SimpleDhcp(false, [automatic]) &&
                !AdapterLease.SimpleDhcp(true, [automatic, manual]) &&
                !AdapterLease.SimpleDhcp(true, [manual with { Address = automatic.Address }]) &&
                !AdapterLease.SimpleDhcp(true, [automatic with { Prefix = PrefixOrigin.Manual }]) &&
                !AdapterLease.SimpleDhcp(true, [automatic with { Suffix = SuffixOrigin.Manual }]) &&
                !AdapterLease.SimpleDhcp(true, [automatic with { Suffix = SuffixOrigin.Other }]) &&
                !AdapterLease.SimpleDhcp(true, [automatic with { PrefixLength = 24 }]) &&
                !AdapterLease.SimpleDhcp(true, [automatic with { Address = Link.Peer }]),
                "only Windows-originated link-local addresses qualify offline");
            check(AdapterLease.AfterChange(true, true, [automatic], false, true) == AdapterLease.State.Other,
                "cached APIPA cannot prove restoration");
            var pending = AdapterLease.AfterChange(true, true, [automatic], false, false);
            check(pending == AdapterLease.State.Offline &&
                await AdapterLease.WaitForRestore(pending, () => AdapterLease.State.Temporary,
                    () => Task.CompletedTask) == AdapterLease.State.Temporary,
                "observe cached APIPA until the temporary address reappears");
        }
        var stale = cached with { Prefix = PrefixOrigin.Dhcp, Suffix = SuffixOrigin.OriginDhcp,
            Address = Link.Peer };
        check(AdapterLease.SimpleDhcp(true, [stale]), "retained DHCP lease permits automatic setup");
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
            AdapterLease.AfterChange(true, true, [manual], false, true) != AdapterLease.State.Dhcp,
            "verify the temporary address is gone");
        var recoveryLease = stale with { Address = Link.Boot };
        check(AdapterLease.SetupReason(1, true, [recoveryLease]) == null &&
            AdapterLease.SetupReason(null, true, [recoveryLease]) == AdapterLease.Unverified &&
            AdapterLease.SetupReason(0, true, [recoveryLease]) == AdapterLease.Unverified &&
            AdapterLease.SetupReason(1, false, [recoveryLease]) == AdapterLease.Unverified &&
            AdapterLease.SetupReason(1, true, [recoveryLease with { Prefix = PrefixOrigin.Manual }]) != null &&
            AdapterLease.SetupReason(1, true, [recoveryLease with { Suffix = SuffixOrigin.Manual }]) != null &&
            AdapterLease.SetupReason(1, true, [recoveryLease, manual]) != null,
            "a previous router's lease permits setup only with one verified DHCP address");
        check(AdapterLease.AfterChange(false, true, [recoveryLease], false, true) == AdapterLease.State.Dhcp &&
            AdapterLease.AfterChange(true, true, [recoveryLease], false, true) == AdapterLease.State.Dhcp &&
            AdapterLease.AfterChange(false, true, [recoveryLease], false, false) == AdapterLease.State.Other &&
            AdapterLease.AfterChange(true, true, [recoveryLease], false, false) == AdapterLease.State.Other &&
            AdapterLease.AfterChange(false, false, [recoveryLease], false, true) != AdapterLease.State.Dhcp &&
            !AdapterLease.Owned([recoveryLease]), "only verified DHCP restoration accepts a new lease at the boot IP");
        foreach (Link.IPv4[] invalid in new Link.IPv4[][] { [manual, cached], [manual with { PrefixLength = 24 }],
            [manual with { Address = local.Address }], [cached with { PrefixLength = 24 }],
            [manual with { Address = Link.Peer }], [recoveryLease with { Prefix = PrefixOrigin.Manual }],
            [recoveryLease with { Suffix = SuffixOrigin.Manual }], [manual, recoveryLease] })
            check(AdapterLease.AfterChange(true, true, invalid, false, true) == AdapterLease.State.Other,
                "conflicting address cannot confirm restoration");
        check(AdapterLease.AfterChange(true, false, [manual], false, false) == AdapterLease.State.Temporary &&
            AdapterLease.AfterChange(false, true, [], false, false) == AdapterLease.State.Dhcp &&
            AdapterLease.AfterChange(false, true, [stale], false, false) == AdapterLease.State.Dhcp &&
            AdapterLease.AfterChange(false, false, [stale], false, false) != AdapterLease.State.Dhcp,
            "exact ownership and restored DHCP remain distinct");
        var temporary = AdapterLease.AfterChange(false, false, [manual], false, false);
        check(AdapterLease.RestoreState(temporary, 0) == AdapterLease.State.Temporary &&
            AdapterLease.RestoreState(temporary, 1) == AdapterLease.State.Temporary &&
            AdapterLease.RestoreState(temporary, null) == AdapterLease.State.Other &&
            AdapterLease.RestoreState(temporary, 2) == AdapterLease.State.Other,
            "temporary static IPv4 may turn off DHCP, but an unknown flag cannot authorize a write");
        check(AdapterLease.RestoreState(AdapterLease.State.Dhcp, 0) == AdapterLease.State.Other &&
            AdapterLease.RestoreState(AdapterLease.State.Dhcp, 1) == AdapterLease.State.Dhcp &&
            AdapterLease.RestoreState(AdapterLease.State.Dhcp, null) == AdapterLease.State.Other,
            "require DHCP confirmation after restoration");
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
        // On link-up the driver can publish an empty address list before the static address returns.
        foreach (var final in new[] { AdapterLease.State.Temporary, AdapterLease.State.Dhcp, AdapterLease.State.Other })
        {
            int reads = 0;
            var result = await AdapterLease.WaitForRestore(AdapterLease.AfterChange(false, false, [], false, false),
                () => ++reads == 1 ? AdapterLease.AfterChange(true, false, [], false, false) : final,
                () => Task.CompletedTask);
            check(reads == 2 && result == final, "carrier alone cannot prove ownership or a settings change");
        }
        check(AdapterLease.AfterChange(false, false, [manual with { Address = Link.Peer }], false, false)
            == AdapterLease.State.Other, "do not wait through a replacement static IP");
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
