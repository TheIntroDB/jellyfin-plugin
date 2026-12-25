// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 TheIntroDB

using System;
using TheIntroDB.Api;
using TheIntroDB.Configuration;
using Xunit;

namespace TheIntroDB.Tests;

public class NotFoundRetryPolicyTests
{
    [Fact]
    public void UnknownPremiereDateWaitsTheDefault()
    {
        // A movie or episode with no premiere date is treated like a back-catalogue item:
        // nothing about it says a submission is likely soon.
        Assert.Equal(
            TimeSpan.FromDays(NotFoundRetryPolicy.DefaultRetryDays),
            NotFoundRetryPolicy.RetryDelay(null, DateTime.UtcNow, 2));
    }

    [Fact]
    public void RecentlyAiredItemsAreRetriedSooner()
    {
        var now = DateTime.UtcNow;

        Assert.Equal(TimeSpan.FromDays(2), NotFoundRetryPolicy.RetryDelay(now.AddDays(-1), now, 2));
        Assert.Equal(TimeSpan.FromDays(2), NotFoundRetryPolicy.RetryDelay(now.AddHours(-3), now, 2));
    }

    public static TheoryData<double, bool> WindowCases => new()
    {
        { 0, true },
        { 6.999, true },
        { NotFoundRetryPolicy.RecentWindowDays, true },          // the window edge still counts as recent
        { NotFoundRetryPolicy.RecentWindowDays + 0.5, false },
        { 90, false }
    };

    [Theory]
    [MemberData(nameof(WindowCases))]
    public void OnlyItemsInsideTheRecentWindowUseTheShortWait(double ageDays, bool isRecent)
    {
        var now = DateTime.UtcNow;

        var delay = NotFoundRetryPolicy.RetryDelay(now.AddDays(-ageDays), now, 2);

        Assert.Equal(TimeSpan.FromDays(isRecent ? 2 : NotFoundRetryPolicy.DefaultRetryDays), delay);
    }

    [Fact]
    public void FuturePremiereWaitsTheDefault()
    {
        // An announced but unaired item cannot have submissions yet, so a short retry
        // would only spend requests on a guaranteed miss.
        var now = DateTime.UtcNow;

        Assert.Equal(
            TimeSpan.FromDays(NotFoundRetryPolicy.DefaultRetryDays),
            NotFoundRetryPolicy.RetryDelay(now.AddDays(7), now, 2));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void DisabledRecentRetryAlwaysWaitsTheDefault(int recentRetryDays)
    {
        var now = DateTime.UtcNow;

        Assert.Equal(
            TimeSpan.FromDays(NotFoundRetryPolicy.DefaultRetryDays),
            NotFoundRetryPolicy.RetryDelay(now.AddDays(-1), now, recentRetryDays));
    }

    [Theory]
    [InlineData(366)]
    [InlineData(100_000)]
    [InlineData(int.MaxValue)]
    public void IntervalIsClampedToTheMaximum(int configuredDays)
    {
        // TimeSpan.FromDays throws near int.MaxValue, and the throw would surface instead
        // of a lookup result.
        var now = DateTime.UtcNow;

        Assert.Equal(
            TimeSpan.FromDays(NotFoundRetryPolicy.MaxRetryDays),
            NotFoundRetryPolicy.RetryDelay(now.AddDays(-1), now, configuredDays));
    }

    [Fact]
    public void ConfiguredIntervalIsUsedAsGiven()
    {
        var now = DateTime.UtcNow;

        Assert.Equal(TimeSpan.FromDays(5), NotFoundRetryPolicy.RetryDelay(now.AddDays(-2), now, 5));
    }

    [Fact]
    public void PremiereDateWithoutAKindIsReadAsUtc()
    {
        // Jellyfin stores a premiere date parsed from metadata, often without a kind.
        // Reading it as local time would shift the age by the machine's offset and push an
        // item that just aired out of the recent window.
        var now = DateTime.UtcNow;
        var premiere = DateTime.SpecifyKind(now.AddDays(-3), DateTimeKind.Unspecified);

        Assert.Equal(TimeSpan.FromDays(2), NotFoundRetryPolicy.RetryDelay(premiere, now, 2));
    }

    [Fact]
    public void LocalPremiereDateIsConvertedBeforeTheAgeIsMeasured()
    {
        var now = DateTime.UtcNow;

        // The same instant as "exactly the window length ago", expressed the way Jellyfin
        // may hand it over: as local time. Reading those ticks as UTC would make the age
        // look off by the machine's offset and lose the recent wait entirely.
        var premiere = DateTime.SpecifyKind(
                now.AddDays(-NotFoundRetryPolicy.RecentWindowDays),
                DateTimeKind.Utc)
            .ToLocalTime();

        Assert.Equal(TimeSpan.FromDays(2), NotFoundRetryPolicy.RetryDelay(premiere, now, 2));
    }

    [Fact]
    public void PolicyDefaultMatchesTheNotFoundCacheDefault()
    {
        // The cache default is the wait a caller with no premiere date gets; the two
        // constants drifting apart would silently change that for every item.
        Assert.Equal(
            TheIntroDbNotFoundCache.DefaultTtl,
            NotFoundRetryPolicy.RetryDelay(null, DateTime.UtcNow, 2));
    }

    [Fact]
    public void DefaultSettingRetriesRecentItemsAfterTwoDays()
    {
        var config = new PluginConfiguration();
        var now = DateTime.UtcNow;

        Assert.Equal(2, config.RecentEpisodeRetryDays);
        Assert.Equal(
            TimeSpan.FromDays(2),
            NotFoundRetryPolicy.RetryDelay(now.AddDays(-1), now, config.RecentEpisodeRetryDays));
    }
}
