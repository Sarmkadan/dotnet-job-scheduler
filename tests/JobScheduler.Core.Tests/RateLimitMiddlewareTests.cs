#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace JobScheduler.Core.Middleware;

public sealed class RateLimitMiddlewareTests
{
    private static readonly RequestDelegate _next = (context) => Task.CompletedTask;
    private readonly Mock<ILogger<RateLimitMiddleware>> _loggerMock = new();
    private readonly RateLimitSettings _defaultSettings = new()
    {
        RequestsPerWindow = 10,
        WindowSizeSeconds = 60
    };

    [Fact]
    public void Constructor_WithNullNext_ThrowsArgumentNullException()
    {
        var loggerMock = new Mock<ILogger<RateLimitMiddleware>>();
        var settings = new RateLimitSettings();

        Assert.Throws<ArgumentNullException>(() => new RateLimitMiddleware(null!, loggerMock.Object, settings));
    }

    [Fact]
    public void Constructor_WithNullLogger_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new RateLimitMiddleware(_next, null!, _defaultSettings));
    }

    [Fact]
    public void Constructor_WithNullSettings_DoesNotThrow()
    {
        var loggerMock = new Mock<ILogger<RateLimitMiddleware>>();
        var middleware = new RateLimitMiddleware(_next, loggerMock.Object, null);
        Assert.NotNull(middleware);
    }

    [Fact]
    public async Task InvokeAsync_WithHealthCheckEndpoint_InvokesNextMiddleware()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/health/live";

        var middleware = new RateLimitMiddleware(_next, _loggerMock.Object, _defaultSettings);
        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_WithAuthenticatedUser_UsesUserIdentifier()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/jobs";
        context.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "testuser") }));

        var middleware = new RateLimitMiddleware(_next, _loggerMock.Object, _defaultSettings);
        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_WithUnauthenticatedUser_UsesIpIdentifier()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/jobs";
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("192.168.1.1");

        var middleware = new RateLimitMiddleware(_next, _loggerMock.Object, _defaultSettings);
        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_WithRateLimitExceeded_Returns429Status()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/jobs";
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("192.168.1.100");

        // Create middleware with settings that allow only 1 request
        var settings = new RateLimitSettings { RequestsPerWindow = 1, WindowSizeSeconds = 60 };
        var middleware = new RateLimitMiddleware(_next, _loggerMock.Object, settings);

        // First request should succeed
        await middleware.InvokeAsync(context);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);

        // Second request should be rate limited
        var context2 = new DefaultHttpContext();
        context2.Request.Path = "/api/jobs";
        context2.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("192.168.1.100");
        await middleware.InvokeAsync(context2);

        Assert.Equal(StatusCodes.Status429TooManyRequests, context2.Response.StatusCode);
        Assert.Equal("60", context2.Response.Headers["Retry-After"]);
    }

    [Fact]
    public void RateLimitBucket_AllowRequest_WithEmptyQueue_ReturnsTrue()
    {
        var bucket = new RateLimitBucket(10, 60);
        Assert.True(bucket.AllowRequest());
    }

    [Fact]
    public void RateLimitBucket_AllowRequest_WithRequestsUnderLimit_ReturnsTrue()
    {
        var bucket = new RateLimitBucket(5, 60);

        Assert.True(bucket.AllowRequest());
        Assert.True(bucket.AllowRequest());
        Assert.True(bucket.AllowRequest());
        Assert.True(bucket.AllowRequest());
        Assert.True(bucket.AllowRequest());
    }

    [Fact]
    public void RateLimitBucket_AllowRequest_WithRequestsAtLimit_ReturnsTrue()
    {
        var bucket = new RateLimitBucket(3, 60);

        Assert.True(bucket.AllowRequest());
        Assert.True(bucket.AllowRequest());
        Assert.True(bucket.AllowRequest());
    }

    [Fact]
    public void RateLimitBucket_AllowRequest_WithRequestsOverLimit_ReturnsFalse()
    {
        var bucket = new RateLimitBucket(2, 60);

        Assert.True(bucket.AllowRequest());
        Assert.True(bucket.AllowRequest());
        Assert.False(bucket.AllowRequest());
    }

    [Fact]
    public void RateLimitBucket_AllowRequest_WithExpiredRequests_RemovesOldRequests()
    {
        var bucket = new RateLimitBucket(3, 1); // 1 second window

        // Add requests with timestamps
        var allowRequestMethod = typeof(RateLimitBucket).GetMethod("AllowRequest",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);

        // First request
        Assert.True((bool)allowRequestMethod!.Invoke(bucket, null)!);

        // Wait for window to expire
        System.Threading.Thread.Sleep(1500);

        // Should be able to add new requests after expiration
        Assert.True((bool)allowRequestMethod!.Invoke(bucket, null)!);
    }

    [Fact]
    public void RateLimitBucket_IsExpired_WithFreshBucket_ReturnsFalse()
    {
        var bucket = new RateLimitBucket(10, 60);
        var isExpiredProperty = typeof(RateLimitBucket).GetProperty("IsExpired");
        Assert.NotNull(isExpiredProperty);
        var isExpired = (bool)isExpiredProperty.GetValue(bucket)!;
        Assert.False(isExpired);
    }

    [Fact]
    public void RateLimitBucket_IsExpired_WithOldBucket_ReturnsTrue()
    {
        // Create bucket with 1 second window
        var bucket = new RateLimitBucket(10, 1);

        // Wait for it to expire
        System.Threading.Thread.Sleep(2000);

        var isExpiredProperty = typeof(RateLimitBucket).GetProperty("IsExpired");
        Assert.NotNull(isExpiredProperty);
        var isExpired = (bool)isExpiredProperty.GetValue(bucket)!;
        Assert.True(isExpired);
    }

    [Fact]
    public void RateLimitBucket_Constructor_WithZeroRequests_DoesNotThrow()
    {
        // RateLimitBucket doesn't validate constructor parameters
        var bucket = new RateLimitBucket(0, 60);
        Assert.NotNull(bucket);
    }

    [Fact]
    public void RateLimitBucket_Constructor_WithNegativeWindow_DoesNotThrow()
    {
        // RateLimitBucket doesn't validate constructor parameters
        var bucket = new RateLimitBucket(10, -1);
        Assert.NotNull(bucket);
    }

    [Fact]
    public void RateLimitSettings_DefaultValues_AreCorrect()
    {
        var settings = new RateLimitSettings();
        Assert.Equal(1000, settings.RequestsPerWindow);
        Assert.Equal(60, settings.WindowSizeSeconds);
    }

    [Fact]
    public void RateLimitSettings_CustomValues_AreApplied()
    {
        var settings = new RateLimitSettings { RequestsPerWindow = 50, WindowSizeSeconds = 30 };
        Assert.Equal(50, settings.RequestsPerWindow);
        Assert.Equal(30, settings.WindowSizeSeconds);
    }

    [Fact]
    public async Task InvokeAsync_ParallelRequests_RespectsLimit()
    {
        // Arrange: limit 100, fire 200 parallel requests
        var settings = new RateLimitSettings { RequestsPerWindow = 100, WindowSizeSeconds = 60 };
        var middleware = new RateLimitMiddleware(_next, _loggerMock.Object, settings);

        var tasks = new List<Task>();
        var successCount = 0;
        var failCount = 0;
        var lockObj = new object();

        for (int i = 0; i < 200; i++)
        {
            var context = new DefaultHttpContext();
            context.Request.Path = "/api/jobs";
            context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("10.0.0.1");

            tasks.Add(Task.Run(async () =>
            {
                await middleware.InvokeAsync(context);
                lock (lockObj)
                {
                    if (context.Response.StatusCode == StatusCodes.Status200OK)
                        successCount++;
                    else
                        failCount++;
                }
            }));
        }

        await Task.WhenAll(tasks);

        // Exactly 100 should pass, 100 should fail
        Assert.Equal(100, successCount);
        Assert.Equal(100, failCount);
    }

    [Fact]
    public async Task GetOrCreateBucket_PrunesExpiredBuckets_WhenCountGrowsLarge()
    {
        // Arrange
        var settings = new RateLimitSettings { RequestsPerWindow = 10, WindowSizeSeconds = 1 };
        var middleware = new RateLimitMiddleware(_next, _loggerMock.Object, settings);

        // Add 25 buckets (more than 2 * RequestsPerWindow = 20) to trigger pruning
        for (int i = 0; i < 25; i++)
        {
            var context = new DefaultHttpContext();
            context.Request.Path = "/api/jobs";
            context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse($"10.0.0.{i}");
            await middleware.InvokeAsync(context);
        }

        // Wait for buckets to expire
        await Task.Delay(1500);

        // Add one more request to trigger pruning
        var context2 = new DefaultHttpContext();
        context2.Request.Path = "/api/jobs";
        context2.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("10.0.0.99");
        await middleware.InvokeAsync(context2);

        // Verify expired buckets were pruned by checking internal state via reflection
        var bucketsField = typeof(RateLimitMiddleware).GetField("_buckets",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(bucketsField);
        var buckets = bucketsField.GetValue(middleware) as ConcurrentDictionary<string, RateLimitBucket>;
        Assert.NotNull(buckets);

        // Should have pruned the 25 expired buckets, leaving only the new one
        Assert.True(buckets.Count <= 2, $"Expected at most 2 buckets after pruning, got {buckets.Count}");
    }

    [Fact]
    public async Task RateLimitBucket_IsExpired_BasedOnLastRequestTime()
    {
        // Arrange: 1 second window
        var bucket = new RateLimitBucket(10, 1);

        // Act: make a request
        Assert.True(bucket.AllowRequest());

        // Wait less than window - should not be expired
        await Task.Delay(500);
        Assert.False(bucket.IsExpired);

        // Wait for window to pass since last request
        await Task.Delay(1000);
        Assert.True(bucket.IsExpired);
    }

    [Fact]
    public async Task RateLimitBucket_AllowRequest_ThreadSafe()
    {
        // Arrange
        var bucket = new RateLimitBucket(100, 60);
        var tasks = new List<Task>();
        var successCount = 0;
        var lockObj = new object();

        // Fire 200 parallel requests
        for (int i = 0; i < 200; i++)
        {
            tasks.Add(Task.Run(() =>
            {
                if (bucket.AllowRequest())
                {
                    lock (lockObj) successCount++;
                }
            }));
        }

        await Task.WhenAll(tasks);

        // Exactly 100 should succeed
        Assert.Equal(100, successCount);
    }
}
