// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 TheIntroDB

using System;
using System.Collections.Generic;
using TheIntroDB.Api;
using TheIntroDB.Configuration;
using TheIntroDB.Providers;
using Xunit;

namespace TheIntroDB.Tests;

public class ExistingSegmentsTests
{
    public static TheoryData<int, int, bool, bool> Cases => new()
    {
        { 0, 0, false, false }, // nothing stored: fetch
        { 0, 0, true, false },  // nothing stored, refresh irrelevant: fetch
        { 0, 2, false, true },  // another provider's segments are served: keep
        { 2, 2, false, true },  // own segments, not due: keep
        { 2, 2, true, false },  // own segments, due: refresh
        { 2, 3, true, true },   // own segments due, but another provider's are served too: keep
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void KeepsExistingSegmentsOnlyForServedOtherProvidersOrFreshOwnSegments(int ownCount, int servedCount, bool refreshDue, bool expected)
    {
        Assert.Equal(expected, TheIntroDbSegmentProvider.ShouldKeepExistingSegments(ownCount, servedCount, refreshDue));
    }

    public static TheoryData<long?, long?, bool, bool> StampCases => new()
    {
        { 0L, 0L, true, false },        // 0/0 marks the segment as absent
        { null, null, false, false },   // neither boundary
        { 10_000L, 20_000L, true, true }, // a normal range
        { 10_000L, null, false, true }, // credits: an open end is usable
        { 10_000L, null, true, false }  // intro: an open end is not
    };

    [Theory]
    [MemberData(nameof(StampCases))]
    public void ConfirmedAbsentSegmentsDoNotCountAsData(long? startMs, long? endMs, bool endRequired, bool expected)
    {
        // The API answers 0/0 for a segment it has confirmed absent. Treating that as data
        // would keep such an answer from ever being remembered, and the item would be
        // requested again on every scan (emby-plugin#41).
        var stamps = new List<SegmentTimestamp> { new() { StartMs = startMs, EndMs = endMs } };

        Assert.Equal(expected, TheIntroDbSegmentProvider.HasUsableStamp(stamps, endRequired));
        Assert.False(TheIntroDbSegmentProvider.HasUsableStamp(null, endRequired));
    }

    [Fact]
    public void RuntimeDependentEmptyAnswersAreRecognised()
    {
        // A usable record of an ENABLED type can only have been dropped by AddSegment (no
        // end and no runtime, or a start past the media end), and the API also picks a
        // release version by duration, so that empty answer depends on the runtime and must
        // not be cached. A usable record of a DISABLED type means enabling it has to fetch
        // the item straight away. Only a response with neither is remembered.
        var media = new MediaResponse();
        media.Credits.Add(new SegmentTimestamp { StartMs = 1_300_000 });
        var creditsEnabled = new PluginConfiguration
        {
            EnableIntro = false,
            EnableRecap = false,
            EnableCredits = true,
            EnablePreview = false
        };
        var creditsDisabled = new PluginConfiguration
        {
            EnableIntro = false,
            EnableRecap = false,
            EnableCredits = false,
            EnablePreview = false
        };

        Assert.True(TheIntroDbSegmentProvider.HasUsableRecords(media, creditsEnabled, enabled: true));
        Assert.False(TheIntroDbSegmentProvider.HasUsableRecords(media, creditsEnabled, enabled: false));
        Assert.True(TheIntroDbSegmentProvider.HasUsableRecords(media, creditsDisabled, enabled: false));
        Assert.False(TheIntroDbSegmentProvider.HasUsableRecords(media, creditsDisabled, enabled: true));
        Assert.False(TheIntroDbSegmentProvider.HasUsableRecords(new MediaResponse(), creditsEnabled, enabled: true));
    }

    [Fact]
    public void EmptyAnswerKeyIsScopedToTheRequestThatProducedIt()
    {
        // The API selects a release version by duration and returns the key holder's
        // pending submissions only when a key is sent, so neither an empty answer for one
        // release nor one obtained anonymously speaks for another request. The key is never
        // the bare media identity the 404 uses.
        const string lookupKey = "episode:tvdb:1396:1:1";
        var anonymised = TheIntroDbSegmentProvider.BuildEmptyAnswerKey(lookupKey, 1_200_000, hasApiKey: false);
        var signedIn = TheIntroDbSegmentProvider.BuildEmptyAnswerKey(lookupKey, 1_200_000, hasApiKey: true);
        var otherRuntime = TheIntroDbSegmentProvider.BuildEmptyAnswerKey(lookupKey, 1_440_000, hasApiKey: false);
        var noRuntime = TheIntroDbSegmentProvider.BuildEmptyAnswerKey(lookupKey, null, hasApiKey: false);

        Assert.NotEqual(anonymised, signedIn);
        Assert.NotEqual(anonymised, otherRuntime);
        Assert.NotEqual(anonymised, noRuntime);
        Assert.NotEqual(lookupKey, anonymised);
        Assert.NotEqual(lookupKey, noRuntime);
        Assert.Equal(anonymised, TheIntroDbSegmentProvider.BuildEmptyAnswerKey(lookupKey, 1_200_000, hasApiKey: false));
    }

    [Theory]
    [InlineData(0.0, 22.5)]
    [InlineData(0.5, 30.0)]
    [InlineData(0.999999, 37.5)]
    public void RefreshTtlSpreadsAroundTheSetting(double jitter, double expectedDays)
    {
        Assert.Equal(expectedDays, TheIntroDbSegmentProvider.RefreshTtl(30, jitter).TotalDays, 3);
    }
}
