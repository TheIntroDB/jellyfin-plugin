// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 TheIntroDB

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using TheIntroDB.Api;
using Xunit;

namespace TheIntroDB.Tests;

public class TheIntroDbNotFoundCacheTests
{
    [Fact]
    public void RememberedKeyIsAHitAndPersistsAcrossInstances()
    {
        var path = GetTempCachePath();
        try
        {
            var cache = new TheIntroDbNotFoundCache(path);
            Assert.False(cache.TryGetHit("ep:tmdb:1396:1:1"));
            cache.RememberNotFound("ep:tmdb:1396:1:1");
            Assert.True(cache.TryGetHit("ep:tmdb:1396:1:1"));
            cache.Save();

            var reloaded = new TheIntroDbNotFoundCache(path);
            Assert.True(reloaded.TryGetHit("ep:tmdb:1396:1:1"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RememberHoldsForTheGivenTtl()
    {
        var cache = new TheIntroDbNotFoundCache(null);

        cache.Remember("item:a", TimeSpan.FromDays(30));
        cache.Remember("item:b", TimeSpan.FromDays(-1));

        Assert.True(cache.TryGetHit("item:a"));
        Assert.False(cache.TryGetHit("item:b"));
    }

    [Fact]
    public void ExpiredPersistedEntriesAreDroppedOnLoad()
    {
        var path = GetTempCachePath();
        try
        {
            File.WriteAllText(path, "{\"mov:tmdb:603\":\"2000-01-01T00:00:00Z\"}");
            var cache = new TheIntroDbNotFoundCache(path);
            Assert.False(cache.TryGetHit("mov:tmdb:603"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void MemoryOnlyCacheIgnoresSaveAndKeepsHits()
    {
        var cache = new TheIntroDbNotFoundCache(null);
        cache.RememberNotFound("ep:imdb:tt1234567:2:3");
        cache.Save();
        Assert.True(cache.TryGetHit("ep:imdb:tt1234567:2:3"));
    }

    [Fact]
    public void CorruptCacheFileDegradesToMemoryOnly()
    {
        var path = GetTempCachePath();
        try
        {
            File.WriteAllText(path, "{not valid json");
            var cache = new TheIntroDbNotFoundCache(path);
            cache.RememberNotFound("ep:tvdb:12345:1:1");
            Assert.True(cache.TryGetHit("ep:tvdb:12345:1:1"));
            cache.Save();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ClearRemovesEntriesAndDeletesFile()
    {
        var path = GetTempCachePath();
        try
        {
            var cache = new TheIntroDbNotFoundCache(path);
            cache.RememberNotFound("ep:tmdb:1396:1:1");
            cache.RememberNotFound("mov:tmdb:603");
            cache.Save();

            Assert.Equal(2, cache.Clear());
            Assert.False(cache.TryGetHit("ep:tmdb:1396:1:1"));
            Assert.False(cache.TryGetHit("mov:tmdb:603"));
            Assert.False(File.Exists(path));

            var reloaded = new TheIntroDbNotFoundCache(path);
            Assert.False(reloaded.TryGetHit("ep:tmdb:1396:1:1"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ExplicitTtlBecomesTheStoredExpiry()
    {
        var path = GetTempCachePath();
        try
        {
            var cache = new TheIntroDbNotFoundCache(path);
            // A recently aired item is remembered for days, not for the 14-day default.
            cache.RememberNotFound("ep:tvdb:1396:1:1", TimeSpan.FromDays(2));
            cache.Save();

            var persisted = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllText(path));
            Assert.NotNull(persisted);
            Assert.True(persisted!.TryGetValue("ep:tvdb:1396:1:1", out var expiresUtc));
            Assert.InRange((expiresUtc - DateTime.UtcNow).TotalDays, 1.9, 2.0);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-60)]
    public void NonPositiveTtlRecordsNothing(int ttlSeconds)
    {
        // An entry that expires the moment it is written would only make the item look
        // cached while it is requested again on the next scan.
        var cache = new TheIntroDbNotFoundCache(null);
        cache.RememberNotFound("mov:tmdb:603", TimeSpan.FromSeconds(ttlSeconds));

        Assert.False(cache.TryGetHit("mov:tmdb:603"));
    }

    private static string GetTempCachePath()
    {
        return Path.Combine(Path.GetTempPath(), "tidb-notfound-" + Path.GetRandomFileName() + ".json");
    }
}
