// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Collections.Concurrent;

namespace Masa.Auth.Web.Sso.Infrastructure.Cimd;

public interface ICimDOutboundRateLimiter
{
    /// <summary>尝试为目标出站抓取 URL 获取 1 次配额：同一 host 在 60 秒窗口内最多 30 次；配额不足返回 false（不抛异常）。</summary>
    bool TryAcquire(string targetUrl);
}

/// <summary>
/// CIMD 出站抓取限流器（进程内、按目标域名 host 固定窗口 30 次/分钟，CIMD -03 §6.2 本地策略常量）。
/// 不依赖 Redis：即使 Redis 故障时 SSRF 出站防护依然有效。进程级限制，多实例部署时各实例独立计数。
/// 带过期窗口惰性清理，防止攻击者用海量随机子域名撑爆内存字典。
/// </summary>
public sealed class CimDOutboundRateLimiter : ICimDOutboundRateLimiter
{
    public const int PermitLimit = 30;
    public static readonly TimeSpan WindowDuration = TimeSpan.FromMinutes(1);
    const int MaxTrackedHostsBeforeCleanup = 4096;

    readonly ConcurrentDictionary<string, HostWindow> _windows = new(StringComparer.Ordinal);
    readonly TimeProvider _timeProvider;

    public CimDOutboundRateLimiter() : this(TimeProvider.System)
    {
    }

    public CimDOutboundRateLimiter(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public bool TryAcquire(string targetUrl)
    {
        if (string.IsNullOrWhiteSpace(targetUrl)
            || !Uri.TryCreate(targetUrl, UriKind.Absolute, out var uri)
            || string.IsNullOrEmpty(uri.Host))
        {
            // 非 URL 输入交给后续 URL 语法校验返回具体错误，不在限流器吞掉
            return true;
        }

        var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var host = uri.Host.ToLowerInvariant();
        var window = _windows.GetOrAdd(host, _ => new HostWindow(nowMs));

        lock (window)
        {
            var elapsed = nowMs - window.WindowStartMs;
            if (elapsed >= WindowDuration.TotalMilliseconds || elapsed < 0)
            {
                window.WindowStartMs = nowMs;
                window.Count = 0;
            }

            if (window.Count >= PermitLimit) return false;

            window.Count++;
        }

        if (_windows.Count > MaxTrackedHostsBeforeCleanup) PruneExpiredWindows(nowMs);
        return true;
    }

    void PruneExpiredWindows(long nowMs)
    {
        foreach (var pair in _windows)
        {
            long startMs;
            lock (pair.Value) startMs = pair.Value.WindowStartMs;
            if (nowMs - startMs >= WindowDuration.TotalMilliseconds)
            {
                _windows.TryRemove(pair.Key, out _);
            }
        }
    }

    sealed class HostWindow
    {
        public long WindowStartMs;
        public int Count;

        public HostWindow(long windowStartMs)
        {
            WindowStartMs = windowStartMs;
        }
    }
}
