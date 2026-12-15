using Lantern.Core.Control;
using Lantern.Core.Settings;
using Lantern.Core.Usage;

namespace Lantern.Core.Tests;

public sealed class UsageTrackerTests
{
    private const string Mac = "E261190DBD54";
    private const string OtherMac = "AABBCCDDEEFF";
    private const long Mb = 1024L * 1024;

    [Fact]
    public void Record_SplitsDownloadAndUploadPerDay()
    {
        var clock = new WallClock(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
        var tracker = new UsageTracker(clock.Read);

        tracker.Record(Mac, TrafficDirection.Download, 700);
        tracker.Record(Mac, TrafficDirection.Upload, 300);
        clock.Set(new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero));
        tracker.Record(Mac, TrafficDirection.Download, 50);

        var yesterday = tracker.GetTotals(Mac, new DateOnly(2026, 12, 15), new DateOnly(2026, 12, 15));
        var today = tracker.GetTotals(Mac, UsagePeriod.Today);

        Assert.Equal(700, yesterday.DownloadBytes);
        Assert.Equal(300, yesterday.UploadBytes);
        Assert.Equal(1_000, yesterday.TotalBytes);
        Assert.Equal(50, today.TotalBytes);
    }

    [Fact]
    public void Record_AcceptsMacAddressesInAnyFormat()
    {
        var tracker = new UsageTracker(new WallClock(Noon(2026, 12, 15)).Read);

        tracker.Record("e2:61:19:0d:bd:54", TrafficDirection.Download, 10);
        tracker.Record(Mac, TrafficDirection.Download, 5);

        Assert.Equal(15, tracker.GetTotals(Mac, UsagePeriod.Today).TotalBytes);
    }

    [Fact]
    public void DailyQuota_BlocksWhenReachedAndReleasesAfterMidnightWithoutTraffic()
    {
        var clock = new WallClock(Noon(2026, 12, 15));
        var tracker = new UsageTracker(clock.Read);
        tracker.SetQuota(Mac, new QuotaRule(DailyBytes: 10 * Mb));

        tracker.Record(Mac, TrafficDirection.Download, 9 * Mb);
        Assert.Equal(QuotaState.Within, tracker.GetEnforcement(Mac).State);

        tracker.Record(Mac, TrafficDirection.Download, Mb);
        var blocked = tracker.GetEnforcement(Mac);
        Assert.Equal(QuotaState.Blocked, blocked.State);
        Assert.Equal(UsagePeriod.Today, blocked.Period);

        // A blocked device sends no counted traffic, so the day must roll over on its own.
        clock.Set(Noon(2026, 12, 16));
        Assert.Equal(QuotaState.Within, tracker.GetEnforcement(Mac).State);
    }

    [Fact]
    public void Quota_OfOneDeviceDoesNotAffectAnother()
    {
        var tracker = new UsageTracker(new WallClock(Noon(2026, 12, 15)).Read);
        tracker.SetQuota(Mac, new QuotaRule(DailyBytes: 100));

        tracker.Record(Mac, TrafficDirection.Download, 100);
        tracker.Record(OtherMac, TrafficDirection.Download, 100);

        Assert.Equal(QuotaState.Blocked, tracker.GetEnforcement(Mac).State);
        Assert.Equal(QuotaState.Within, tracker.GetEnforcement(OtherMac).State);
    }

    [Fact]
    public void WeeklyQuota_UsesSaturdayWeekStart()
    {
        var clock = new WallClock(Noon(2026, 12, 11)); // Friday: last day of the week
        var tracker = new UsageTracker(clock.Read);
        tracker.SetQuota(Mac, new QuotaRule(WeeklyBytes: 1_000));

        tracker.Record(Mac, TrafficDirection.Download, 1_000);
        Assert.Equal(QuotaState.Blocked, tracker.GetEnforcement(Mac).State);

        clock.Set(Noon(2026, 12, 12)); // Saturday: a new week begins
        Assert.Equal(QuotaState.Within, tracker.GetEnforcement(Mac).State);
        Assert.Equal(0, tracker.GetTotals(Mac, UsagePeriod.Week).TotalBytes);

        clock.Set(Noon(2026, 12, 15)); // Tuesday of the new week
        tracker.Record(Mac, TrafficDirection.Upload, 400);
        Assert.Equal(400, tracker.GetTotals(Mac, UsagePeriod.Week).TotalBytes);
    }

    [Fact]
    public void MonthlyQuota_RestartsOnConfiguredResetDay()
    {
        var clock = new WallClock(Noon(2026, 12, 14));
        var tracker = new UsageTracker(clock.Read, new UsageCalendar(DayOfWeek.Saturday, 15));
        tracker.SetQuota(Mac, new QuotaRule(MonthlyBytes: 5_000));

        tracker.Record(Mac, TrafficDirection.Download, 5_000);
        Assert.Equal(QuotaState.Blocked, tracker.GetEnforcement(Mac).State);
        Assert.Equal(UsagePeriod.Month, tracker.GetEnforcement(Mac).Period);

        clock.Set(Noon(2026, 12, 15));
        Assert.Equal(QuotaState.Within, tracker.GetEnforcement(Mac).State);

        clock.Set(Noon(2027, 1, 3));
        tracker.Record(Mac, TrafficDirection.Download, 1_000);
        Assert.Equal(1_000, tracker.GetTotals(Mac, UsagePeriod.Month).TotalBytes);
    }

    [Fact]
    public void ThrottleAction_ReportsConfiguredSpeedAndFallsBackToBlockWithoutOne()
    {
        var tracker = new UsageTracker(new WallClock(Noon(2026, 12, 15)).Read);
        tracker.SetQuota(
            Mac,
            new QuotaRule(DailyBytes: 100, Action: QuotaAction.Throttle, ThrottleKiloBytesPerSecond: 64));
        tracker.SetQuota(
            OtherMac,
            new QuotaRule(DailyBytes: 100, Action: QuotaAction.Throttle, ThrottleKiloBytesPerSecond: 0));

        tracker.Record(Mac, TrafficDirection.Download, 100);
        tracker.Record(OtherMac, TrafficDirection.Download, 100);

        var throttled = tracker.GetEnforcement(Mac);
        Assert.Equal(QuotaState.Throttled, throttled.State);
        Assert.Equal(64, throttled.ThrottleKiloBytesPerSecond);
        Assert.Equal(QuotaState.Blocked, tracker.GetEnforcement(OtherMac).State);
    }

    [Fact]
    public void RaisingTheQuotaLiftsTheBlockImmediately()
    {
        var tracker = new UsageTracker(new WallClock(Noon(2026, 12, 15)).Read);
        tracker.SetQuota(Mac, new QuotaRule(DailyBytes: 100));
        tracker.Record(Mac, TrafficDirection.Download, 100);
        Assert.Equal(QuotaState.Blocked, tracker.GetEnforcement(Mac).State);

        tracker.SetQuota(Mac, new QuotaRule(DailyBytes: 500));

        Assert.Equal(QuotaState.Within, tracker.GetEnforcement(Mac).State);
    }

    [Fact]
    public void ResetPeriod_ClearsUsageAndLiftsBlock()
    {
        var clock = new WallClock(Noon(2026, 12, 15));
        var tracker = new UsageTracker(clock.Read);
        tracker.SetQuota(Mac, new QuotaRule(DailyBytes: 100));
        clock.Set(Noon(2026, 12, 14));
        tracker.Record(Mac, TrafficDirection.Download, 80);
        clock.Set(Noon(2026, 12, 15));
        tracker.Record(Mac, TrafficDirection.Download, 100);
        Assert.Equal(QuotaState.Blocked, tracker.GetEnforcement(Mac).State);

        tracker.ResetPeriod(Mac, UsagePeriod.Today);

        Assert.Equal(QuotaState.Within, tracker.GetEnforcement(Mac).State);
        Assert.Equal(0, tracker.GetTotals(Mac, UsagePeriod.Today).TotalBytes);
        Assert.Equal(
            80,
            tracker.GetTotals(Mac, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 14)).TotalBytes);
    }

    [Fact]
    public void GetDaily_FillsMissingDaysWithZero()
    {
        var clock = new WallClock(Noon(2026, 12, 13));
        var tracker = new UsageTracker(clock.Read);
        tracker.Record(Mac, TrafficDirection.Download, 10);
        clock.Set(Noon(2026, 12, 15));
        tracker.Record(Mac, TrafficDirection.Upload, 20);

        var daily = tracker.GetDaily(Mac, new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 15));

        Assert.Equal(4, daily.Count);
        Assert.Equal(0, daily[0].TotalBytes);
        Assert.Equal(10, daily[1].DownloadBytes);
        Assert.Equal(0, daily[2].TotalBytes);
        Assert.Equal(20, daily[3].UploadBytes);
    }

    [Fact]
    public void GetDailyAllDevices_AddsEveryDeviceTogether()
    {
        var tracker = new UsageTracker(new WallClock(Noon(2026, 12, 15)).Read);
        tracker.Record(Mac, TrafficDirection.Download, 10);
        tracker.Record(OtherMac, TrafficDirection.Upload, 5);

        var daily = tracker.GetDailyAllDevices(new DateOnly(2026, 12, 15), new DateOnly(2026, 12, 15));

        Assert.Single(daily);
        Assert.Equal(10, daily[0].DownloadBytes);
        Assert.Equal(5, daily[0].UploadBytes);
    }

    [Fact]
    public void GetProgress_ReportsTodayWeekAndMonth()
    {
        var clock = new WallClock(Noon(2026, 12, 1));
        var tracker = new UsageTracker(clock.Read);
        tracker.Record(Mac, TrafficDirection.Download, 1_000);
        clock.Set(Noon(2026, 12, 13)); // Sunday, one day into the week that began Saturday 12th
        tracker.Record(Mac, TrafficDirection.Download, 100);
        clock.Set(Noon(2026, 12, 15));
        tracker.Record(Mac, TrafficDirection.Upload, 10);

        var progress = tracker.GetProgress(Mac);

        Assert.Equal(10, progress.Today.TotalBytes);
        Assert.Equal(110, progress.Week.TotalBytes);
        Assert.Equal(1_110, progress.Month.TotalBytes);
    }

    [Fact]
    public void Calendar_ComputesPreviousWeekAndMonthRanges()
    {
        var calendar = new UsageCalendar(DayOfWeek.Saturday, 15);
        var today = new DateOnly(2026, 12, 20);

        var week = calendar.PreviousWeek(new DateOnly(2026, 12, 15));
        var month = calendar.PreviousMonth(today);

        Assert.Equal(new DateOnly(2026, 12, 5), week.Start);
        Assert.Equal(new DateOnly(2026, 12, 11), week.End);
        Assert.Equal(new DateOnly(2026, 11, 15), month.Start);
        Assert.Equal(new DateOnly(2026, 12, 14), month.End);
    }

    [Fact]
    public void Calendar_ClampsResetDayToSafeRange()
    {
        Assert.Equal(28, new UsageCalendar(DayOfWeek.Saturday, 31).ResetDay);
        Assert.Equal(1, new UsageCalendar(DayOfWeek.Saturday, 0).ResetDay);
    }

    [Fact]
    public void Policy_BlocksQuotaExceededDeviceAndLeavesOthersAlone()
    {
        var wall = new WallClock(Noon(2026, 12, 15));
        var policy = new TrafficPolicy(usage: new UsageTracker(wall.Read));
        policy.SetQuota(Mac, new QuotaRule(DailyBytes: 1_000));

        Assert.True(policy.ShouldForward(Mac, TrafficDirection.Download, 500));
        policy.Usage.Record(Mac, TrafficDirection.Download, 1_000);

        Assert.False(policy.ShouldForward(Mac, TrafficDirection.Download, 500));
        Assert.False(policy.ShouldForward(Mac, TrafficDirection.Upload, 40));
        Assert.True(policy.ShouldForward(OtherMac, TrafficDirection.Download, 500));
        Assert.True(policy.IsQuotaBlocked(Mac));
    }

    [Fact]
    public void Policy_ThrottledDeviceIsLimitedToConfiguredSpeed()
    {
        var wall = new WallClock(Noon(2026, 12, 15));
        var seconds = new SecondsClock();
        var policy = new TrafficPolicy(seconds.Read, new UsageTracker(wall.Read));
        policy.SetQuota(
            Mac,
            new QuotaRule(DailyBytes: 1_000, Action: QuotaAction.Throttle, ThrottleKiloBytesPerSecond: 1));
        policy.Usage.Record(Mac, TrafficDirection.Download, 1_000);

        Assert.True(policy.ShouldForward(Mac, TrafficDirection.Download, 1_500));
        Assert.False(policy.ShouldForward(Mac, TrafficDirection.Download, 1));

        seconds.Value = 1;

        Assert.True(policy.ShouldForward(Mac, TrafficDirection.Download, 1_000));
        Assert.False(policy.ShouldForward(Mac, TrafficDirection.Download, 1));
    }

    [Fact]
    public void Policy_DeviceRuleStillAppliesWhileWithinQuota()
    {
        var wall = new WallClock(Noon(2026, 12, 15));
        var policy = new TrafficPolicy(usage: new UsageTracker(wall.Read));
        policy.SetQuota(Mac, new QuotaRule(DailyBytes: 1_000_000));
        policy.SetRule(Mac, new TrafficRule(true, 0, 0));

        Assert.False(policy.ShouldForward(Mac, TrafficDirection.Download, 10));
    }

    [Fact]
    public async Task Store_RoundTripsHistoryAndSkipsRedundantSaves()
    {
        var directory = NewTempDirectory();
        try
        {
            var clock = new WallClock(Noon(2026, 12, 15));
            var tracker = new UsageTracker(clock.Read);
            tracker.Record(Mac, TrafficDirection.Download, 700);
            tracker.Record(Mac, TrafficDirection.Upload, 300);
            var store = new UsageStore(directory);

            Assert.True(await store.SaveIfChangedAsync(tracker));
            Assert.False(await store.SaveIfChangedAsync(tracker));

            var restored = new UsageTracker(clock.Read);
            await new UsageStore(directory).LoadAsync(restored);

            var totals = restored.GetTotals(Mac, UsagePeriod.Today);
            Assert.Equal(700, totals.DownloadBytes);
            Assert.Equal(300, totals.UploadBytes);

            tracker.Record(Mac, TrafficDirection.Download, 1);
            Assert.True(await store.SaveIfChangedAsync(tracker));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Store_FallsBackToBackupWhenPrimaryFileIsCorrupt()
    {
        var directory = NewTempDirectory();
        try
        {
            var clock = new WallClock(Noon(2026, 12, 15));
            var tracker = new UsageTracker(clock.Read);
            tracker.Record(Mac, TrafficDirection.Download, 123);
            await new UsageStore(directory).SaveAsync(tracker);
            await File.WriteAllTextAsync(Path.Combine(directory, "usage.json"), "{ not json");

            var restored = new UsageTracker(clock.Read);
            await new UsageStore(directory).LoadAsync(restored);

            Assert.Equal(123, restored.GetTotals(Mac, UsagePeriod.Today).TotalBytes);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Store_IgnoresDaysOlderThanTheRetentionWindow()
    {
        var directory = NewTempDirectory();
        try
        {
            var clock = new WallClock(Noon(2025, 1, 1));
            var tracker = new UsageTracker(clock.Read);
            tracker.Record(Mac, TrafficDirection.Download, 999);
            clock.Set(Noon(2026, 12, 15));
            tracker.Record(Mac, TrafficDirection.Download, 1);
            await new UsageStore(directory).SaveAsync(tracker);

            var restored = new UsageTracker(clock.Read);
            await new UsageStore(directory).LoadAsync(restored);

            Assert.Equal(
                0,
                restored.GetTotals(Mac, new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 1)).TotalBytes);
            Assert.Equal(1, restored.GetTotals(Mac, UsagePeriod.Today).TotalBytes);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SettingsStore_PersistsAndSanitizesQuotaSettings()
    {
        var directory = NewTempDirectory();
        try
        {
            var settings = new AppSettings
            {
                WeekStartsOn = DayOfWeek.Sunday,
                MonthlyResetDay = 40,
            };
            settings.Devices[Mac] = new DevicePreferences
            {
                DailyQuotaGb = 1.5,
                WeeklyQuotaGb = -3,
                MonthlyQuotaGb = 100,
                QuotaAction = QuotaAction.Throttle,
                QuotaThrottleKiloBytesPerSecond = 200,
            };
            var store = new SettingsStore(directory);

            await store.SaveAsync(settings);
            var loaded = await new SettingsStore(directory).LoadAsync();

            var device = loaded.Devices[Mac];
            Assert.Equal(DayOfWeek.Sunday, loaded.WeekStartsOn);
            Assert.Equal(28, loaded.MonthlyResetDay);
            Assert.Equal(1.5, device.DailyQuotaGb);
            Assert.Equal(0, device.WeeklyQuotaGb);
            Assert.Equal(100, device.MonthlyQuotaGb);
            Assert.Equal(QuotaAction.Throttle, device.QuotaAction);

            var rule = device.ToQuotaRule();
            Assert.Equal(UsageUnits.BytesPerGb * 3 / 2, rule.DailyBytes);
            Assert.Equal(0, rule.WeeklyBytes);
            Assert.Equal(200, rule.ThrottleKiloBytesPerSecond);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void MoveDevice_CarriesUsageToTheNewMacSoARotatedMacCannotResetTheQuota()
    {
        var tracker = new UsageTracker(new WallClock(Noon(2026, 12, 15)).Read);
        tracker.Record(Mac, TrafficDirection.Download, 900);
        tracker.Record(OtherMac, TrafficDirection.Download, 40);
        tracker.SetQuota(OtherMac, new QuotaRule(DailyBytes: 1_000));

        tracker.MoveDevice(Mac, OtherMac);

        Assert.Equal(0, tracker.GetTotals(Mac, UsagePeriod.Today).TotalBytes);
        Assert.Equal(940, tracker.GetTotals(OtherMac, UsagePeriod.Today).TotalBytes);
        tracker.Record(OtherMac, TrafficDirection.Download, 60);
        Assert.Equal(QuotaState.Blocked, tracker.GetEnforcement(OtherMac).State);
    }

    [Fact]
    public void IdentityMigration_DoesNotOverwriteADeviceThatAlreadyHasAQuota()
    {
        var settings = new AppSettings();
        settings.Devices["AABBCCDDEE01"] = new DevicePreferences
        {
            LearnedHostName = "Phone",
            MonthlyQuotaGb = 5,
        };
        settings.Devices[Mac] = new DevicePreferences { DailyQuotaGb = 1 };

        var result = DeviceIdentityTracker.Learn(settings, Mac, "Phone", null);

        Assert.Null(result.PreviousMacKey);
        Assert.Equal(1, settings.Devices[Mac].DailyQuotaGb);
        Assert.True(settings.Devices.ContainsKey("AABBCCDDEE01"));
    }

    [Fact]
    public async Task Store_TamperedHugeValuesCannotOverflowIntoNegativeUsage()
    {
        var directory = NewTempDirectory();
        try
        {
            var json =
                "{\"version\":1,\"devices\":{\"E261190DBD54\":[" +
                "{\"date\":\"2026-12-15\",\"downloadBytes\":9223372036854775807,\"uploadBytes\":9223372036854775807}," +
                "{\"date\":\"2026-12-14\",\"downloadBytes\":-5,\"uploadBytes\":9223372036854775807}," +
                "{\"date\":\"garbage\",\"downloadBytes\":1,\"uploadBytes\":1}]," +
                "\"not-a-mac\":[{\"date\":\"2026-12-15\",\"downloadBytes\":1,\"uploadBytes\":1}]}}";
            await File.WriteAllTextAsync(Path.Combine(directory, "usage.json"), json);
            var tracker = new UsageTracker(new WallClock(Noon(2026, 12, 15)).Read);

            await new UsageStore(directory).LoadAsync(tracker);

            var month = tracker.GetTotals(Mac, UsagePeriod.Month);
            Assert.True(month.TotalBytes > 0);
            Assert.True(month.DownloadBytes >= 0 && month.UploadBytes >= 0);
            tracker.SetQuota(Mac, new QuotaRule(DailyBytes: 1_000));
            Assert.Equal(QuotaState.Blocked, tracker.GetEnforcement(Mac).State);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ConcurrentRecordingAndQuotaChangesKeepExactCountsAndNeverThrow()
    {
        var tracker = new UsageTracker(new WallClock(Noon(2026, 12, 15)).Read);
        tracker.SetQuota(Mac, new QuotaRule(DailyBytes: long.MaxValue / 4));
        const int writers = 8;
        const int perWriter = 20_000;
        using var stop = new CancellationTokenSource();

        var readers = Enumerable.Range(0, 2).Select(readerIndex => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                tracker.GetEnforcement(Mac);
                tracker.GetProgress(Mac);
                tracker.ExportSnapshot();
                tracker.SetQuota(Mac, new QuotaRule(DailyBytes: long.MaxValue / 4));
            }
        })).ToArray();
        var tasks = Enumerable.Range(0, writers).Select(index => Task.Run(() =>
        {
            for (var i = 0; i < perWriter; i++)
            {
                tracker.Record(
                    Mac,
                    index % 2 == 0 ? TrafficDirection.Download : TrafficDirection.Upload,
                    10);
            }
        })).ToArray();

        await Task.WhenAll(tasks);
        stop.Cancel();
        await Task.WhenAll(readers);

        var totals = tracker.GetTotals(Mac, UsagePeriod.Today);
        Assert.Equal(writers / 2 * perWriter * 10L, totals.DownloadBytes);
        Assert.Equal(writers / 2 * perWriter * 10L, totals.UploadBytes);
    }

    [Fact]
    public void Format_ShowsHumanReadableSizes()
    {
        Assert.Equal("0 B", UsageUnits.Format(0));
        Assert.Equal("512 KB", UsageUnits.Format(512 * 1024));
        Assert.Equal("1.5 MB", UsageUnits.Format(Mb + (Mb / 2)));
        Assert.Equal("2.00 GB", UsageUnits.Format(2 * UsageUnits.BytesPerGb));
    }

    private static DateTimeOffset Noon(int year, int month, int day) =>
        new(year, month, day, 12, 0, 0, TimeSpan.Zero);

    private static string NewTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lantern-usage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class WallClock(DateTimeOffset start)
    {
        private DateTimeOffset now = start;

        public DateTimeOffset Read() => now;

        public void Set(DateTimeOffset value) => now = value;
    }

    private sealed class SecondsClock
    {
        public double Value { get; set; }

        public double Read() => Value;
    }
}
