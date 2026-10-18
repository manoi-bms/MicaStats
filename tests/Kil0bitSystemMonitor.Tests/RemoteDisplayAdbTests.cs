using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kil0bitSystemMonitor.Services.RemoteDisplay;
using Xunit;

namespace Kil0bitSystemMonitor.Tests;

public sealed class RemoteDisplayAdbTests
{
    private const string Header = "List of devices attached\r\n";
    private const string Oppo = "ZTFYDAOZUSSCH6SO       device product:CPH2015 model:CPH2015 device:OP4BA2L1 transport_id:1\r\n";
    private const string Locked = "R58N123ABC             unauthorized usb:1-2 transport_id:2\r\n";

    private sealed class FakeAdb : IProcessRunner
    {
        public string Devices = Header;
        public Exception? FailNext;
        public readonly List<string> Calls = new();

        public Task<(int Exit, string Output)> RunAsync(string exe, string args, TimeSpan timeout, CancellationToken ct)
        {
            Calls.Add(args);
            if (FailNext is { } failure)
            {
                FailNext = null;
                throw failure;
            }
            return Task.FromResult((0, args.StartsWith("devices", StringComparison.Ordinal) ? Devices : ""));
        }

        public int Reverses(string serial) =>
            Calls.Count(c => c == $"-s {serial} reverse tcp:47615 tcp:47615");
    }

    private static AdbBridge Bridge(FakeAdb adb, string? path = @"C:\sdk\platform-tools\adb.exe") =>
        new(() => path, adb, 47615);

    [Fact]
    public async Task authorized_phone_gets_reverse_once()
    {
        var adb = new FakeAdb { Devices = Header + Oppo };
        using var bridge = Bridge(adb);

        await bridge.PollOnceAsync(CancellationToken.None);
        await bridge.PollOnceAsync(CancellationToken.None);

        Assert.Equal(1, adb.Reverses("ZTFYDAOZUSSCH6SO"));
        var phone = Assert.Single(bridge.Phones);
        Assert.Equal(("CPH2015", AdbState.Authorized), (phone.Model, phone.State));
    }

    [Fact]
    public async Task phone_side_port_stays_the_default_when_the_pc_port_changes()
    {
        var adb = new FakeAdb { Devices = Header + Oppo };
        using var bridge = new AdbBridge(() => @"C:\sdk\adb.exe", adb, 50000);

        await bridge.PollOnceAsync(CancellationToken.None);

        Assert.Contains("-s ZTFYDAOZUSSCH6SO reverse tcp:47615 tcp:50000", adb.Calls);
    }

    [Fact]
    public async Task replugged_phone_gets_reverse_again()
    {
        var adb = new FakeAdb { Devices = Header + Oppo };
        using var bridge = Bridge(adb);

        await bridge.PollOnceAsync(CancellationToken.None);
        adb.Devices = Header;
        await bridge.PollOnceAsync(CancellationToken.None);
        Assert.Empty(bridge.Phones);
        adb.Devices = Header + Oppo;
        await bridge.PollOnceAsync(CancellationToken.None);

        Assert.Equal(2, adb.Reverses("ZTFYDAOZUSSCH6SO"));
    }

    [Fact]
    public async Task phone_that_went_offline_is_reversed_again_when_back()
    {
        var adb = new FakeAdb { Devices = Header + Oppo };
        using var bridge = Bridge(adb);

        await bridge.PollOnceAsync(CancellationToken.None);
        adb.Devices = Header + Oppo.Replace("       device ", "       offline ");
        await bridge.PollOnceAsync(CancellationToken.None);
        adb.Devices = Header + Oppo;
        await bridge.PollOnceAsync(CancellationToken.None);

        Assert.Equal(2, adb.Reverses("ZTFYDAOZUSSCH6SO"));
    }

    [Fact]
    public async Task unauthorized_phone_is_listed_but_not_reversed()
    {
        var adb = new FakeAdb { Devices = Header + Locked };
        using var bridge = Bridge(adb);
        int changes = 0;
        bridge.Changed += () => changes++;

        await bridge.PollOnceAsync(CancellationToken.None);

        Assert.Equal(AdbState.Unauthorized, Assert.Single(bridge.Phones).State);
        Assert.Equal(0, adb.Reverses("R58N123ABC"));
        Assert.Equal(1, changes);
    }

    [Fact]
    public async Task missing_adb_reports_not_found()
    {
        var adb = new FakeAdb { Devices = Header + Oppo };
        using var bridge = Bridge(adb, path: null);

        await bridge.PollOnceAsync(CancellationToken.None);

        Assert.False(bridge.AdbFound);
        Assert.Empty(adb.Calls);
    }

    [Fact]
    public async Task adb_timeout_does_not_stop_polling()
    {
        var adb = new FakeAdb { Devices = Header + Oppo, FailNext = new TimeoutException() };
        using var bridge = Bridge(adb);

        await bridge.PollOnceAsync(CancellationToken.None);
        await bridge.PollOnceAsync(CancellationToken.None);

        Assert.Equal(1, adb.Reverses("ZTFYDAOZUSSCH6SO"));
    }

    [Fact]
    public void configured_adb_path_wins_and_missing_files_are_skipped()
    {
        string dir = Path.Combine(Path.GetTempPath(), "micastats-adb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string adb = Path.Combine(dir, "adb.exe");
        File.WriteAllText(adb, "");
        try
        {
            Assert.Equal(adb, AdbBridge.FindAdb(adb));
            Assert.Equal(adb, AdbBridge.FindAdb(dir));
            Assert.NotEqual(Path.Combine(dir, "missing.exe"), AdbBridge.FindAdb(Path.Combine(dir, "missing.exe")));
        }
        finally { Directory.Delete(dir, true); }
    }
}
