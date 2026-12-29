using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FocusLock.Security;
using LockService;
using LockService.Security;
using LockService.WebApp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LockService.Tests;

public sealed class FamilyPwaTests
{
    [Fact]
    public async Task WebAppEndpointServesFamilyPwaWithSecurityHeadersAndContracts()
    {
        await using var host = await FamilyWebAppFixture.StartAsync();

        using var appResponse = await host.Http.GetAsync("/app");
        Assert.Equal(HttpStatusCode.OK, appResponse.StatusCode);
        Assert.Equal("text/html", appResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal("no-store", appResponse.Headers.CacheControl?.ToString());
        Assert.Contains("worker-src 'self'", Assert.Single(appResponse.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);

        var html = await appResponse.Content.ReadAsStringAsync();

        // Family pairing & per-member auth contracts
        Assert.Contains("X-FocusLock-Member", html, StringComparison.Ordinal);
        Assert.Contains("/api/family/pair", html, StringComparison.Ordinal);
        Assert.Contains("/app/ca.cer", html, StringComparison.Ordinal);
        Assert.Contains("history.replaceState", html, StringComparison.Ordinal);
        Assert.Contains("URLSearchParams", html, StringComparison.Ordinal);
        Assert.Contains("localStorage", html, StringComparison.Ordinal);
        Assert.Contains("sessionStorage", html, StringComparison.Ordinal);
        Assert.Contains("Remember on this phone", html, StringComparison.Ordinal);
        Assert.Contains("Pair This Phone", html, StringComparison.Ordinal);
        Assert.Contains("Admin Master Key", html, StringComparison.Ordinal);

        // Role-gating contracts for Admin, Parent, and Locker
        Assert.Contains("'Admin'", html, StringComparison.Ordinal);
        Assert.Contains("'Parent'", html, StringComparison.Ordinal);
        Assert.Contains("'Locker'", html, StringComparison.Ordinal);
        Assert.Contains("canUnlock", html, StringComparison.Ordinal);
        Assert.Contains("canBonus", html, StringComparison.Ordinal);
        Assert.Contains("canEditSchedule", html, StringComparison.Ordinal);
        Assert.Contains("canEditQuota", html, StringComparison.Ordinal);
        Assert.Contains("canViewAudit", html, StringComparison.Ordinal);

        // Guided iPhone (Safari) & Android (Chrome) install instructions
        Assert.Contains("iPhone (Safari)", html, StringComparison.Ordinal);
        Assert.Contains("Add to Home Screen", html, StringComparison.Ordinal);
        Assert.Contains("Android (Chrome)", html, StringComparison.Ordinal);
        Assert.Contains("Install app", html, StringComparison.Ordinal);
        Assert.Contains("display-mode: standalone", html, StringComparison.Ordinal);

        // Service Worker security headers
        using var swResponse = await host.Http.GetAsync("/app/sw.js");
        Assert.Equal(HttpStatusCode.OK, swResponse.StatusCode);
        Assert.Equal("/app", Assert.Single(swResponse.Headers.GetValues("Service-Worker-Allowed")));
        Assert.Equal("no-cache", swResponse.Headers.CacheControl?.ToString());
    }

    [Fact]
    public void WebAppInlineScriptHandles403AfterSignatureVerificationWithoutClearingCredentialsAndOmitsMemberHeaderForAdmin()
    {
        var script = ExtractInlineScript(WebAppAssets.IndexHtml);

        // 401 may short-circuit before signature verification, but 403 MUST be verified via HMAC first!
        Assert.DoesNotContain("response.status === 401 || response.status === 403", script, StringComparison.Ordinal);
        Assert.Contains("if (response.status === 401)", script, StringComparison.Ordinal);
        Assert.Contains("class PermissionError", script, StringComparison.Ordinal);
        Assert.Contains("if (response.status === 403)", script, StringComparison.Ordinal);
        Assert.Contains("is not permitted to perform this action", script, StringComparison.Ordinal);

        var idx401 = script.IndexOf("if (response.status === 401)", StringComparison.Ordinal);
        var idxVerify = script.IndexOf("await crypto.subtle.verify(", StringComparison.Ordinal);
        var idxRefuseUntrusted = script.IndexOf("refusing untrusted response", StringComparison.Ordinal);
        var idx403 = script.IndexOf("if (response.status === 403)", idxRefuseUntrusted, StringComparison.Ordinal);
        var idxNotOk = script.IndexOf("if (!response.ok)", idx403, StringComparison.Ordinal);

        Assert.True(idx401 >= 0 && idxVerify > idx401, "401 handling must precede response signature verification.");
        Assert.True(idxRefuseUntrusted > idxVerify, "Untrusted response rejection must immediately follow HMAC verify.");
        Assert.True(idx403 > idxRefuseUntrusted, "403 PermissionError handling must run AFTER X-FocusLock-Response-Signature verification.");
        Assert.True(idxNotOk > idx403, "403 PermissionError handling must run before generic !response.ok handling.");

        // 403 must NOT clear stored credentials or sign the user out.
        var block403 = script[idx403..idxNotOk];
        Assert.Contains("throw new PermissionError", block403, StringComparison.Ordinal);
        Assert.DoesNotContain("clearAllStoredAuth", block403, StringComparison.Ordinal);
        Assert.DoesNotContain("state.cryptoKey = null", block403, StringComparison.Ordinal);
        Assert.DoesNotContain("state.auth = null", block403, StringComparison.Ordinal);

        // X-FocusLock-Member is sent only when a paired memberId is present (omitted for legacy Admin Master Key).
        Assert.Contains("if (state.auth && state.auth.memberId)", script, StringComparison.Ordinal);
        Assert.Contains("headers['X-FocusLock-Member'] = state.auth.memberId;", script, StringComparison.Ordinal);

        // Pairing URL cleanup strips ?pair=... immediately from browser history.
        Assert.Contains("history.replaceState(null, '', '/app')", script, StringComparison.Ordinal);
    }

    [Fact]
    public void WebAppInlineScriptHasZeroSvgClassNameAssignments()
    {
        var script = ExtractInlineScript(WebAppAssets.IndexHtml);

        // SVG elements expose SVGAnimatedString for .className; always use setAttribute('class', ...).
        Assert.DoesNotMatch(
            new Regex(@"\b(?:circle|ringProgress|svg|path|rect|line|polyline|polygon|ellipse)\s*\.\s*className\s*="),
            script);
        Assert.Contains("circle.setAttribute('class', 'ring-progress unlocked')", script, StringComparison.Ordinal);
        Assert.Contains("circle.setAttribute('class', 'ring-progress grace')", script, StringComparison.Ordinal);
        Assert.Contains("circle.setAttribute('class', 'ring-progress locked')", script, StringComparison.Ordinal);
    }

    [Fact]
    public void WebAppServiceWorkerNeverCachesApiCertOrPairingQueryStrings()
    {
        var sw = WebAppAssets.ServiceWorkerJs;

        Assert.Contains("url.pathname.startsWith('/api/')", sw, StringComparison.Ordinal);
        Assert.Contains("url.pathname === '/app/ca.cer'", sw, StringComparison.Ordinal);
        Assert.Contains("!url.search", sw, StringComparison.Ordinal);
        Assert.Contains("caches.match(cacheKey)", sw, StringComparison.Ordinal);
    }

    [Fact]
    public void WebAppManifestAndIconAreWellFormed()
    {
        using var doc = JsonDocument.Parse(WebAppAssets.ManifestJson);
        Assert.Equal("FocusLock", doc.RootElement.GetProperty("name").GetString());
        Assert.Equal("/app", doc.RootElement.GetProperty("start_url").GetString());
        Assert.Equal("/app", doc.RootElement.GetProperty("scope").GetString());
        Assert.Equal("standalone", doc.RootElement.GetProperty("display").GetString());

        var svg = XDocument.Parse(WebAppAssets.IconSvg);
        Assert.Equal("svg", svg.Root?.Name.LocalName);
    }

    [Fact]
    public void WebAppServiceWorkerAndInlineScriptParseWithZeroJavaScriptSyntaxErrorsInNode()
    {
        AssertValidJavaScriptSyntax("ServiceWorkerJs", WebAppAssets.ServiceWorkerJs);

        var inlineScript = ExtractInlineScript(WebAppAssets.IndexHtml);
        AssertValidJavaScriptSyntax("IndexHtml <script>", inlineScript);
    }

    private static string ExtractInlineScript(string html)
    {
        var matches = Regex.Matches(html, "<script>([\\s\\S]*?)</script>", RegexOptions.Singleline);
        Assert.True(matches.Count == 1, $"Expected exactly 1 inline <script> block, found {matches.Count}.");
        var script = matches[0].Groups[1].Value;
        Assert.False(string.IsNullOrWhiteSpace(script), "Inline <script> block must not be empty.");
        return script;
    }

    private static void AssertValidJavaScriptSyntax(string assetName, string jsSource)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "node",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add("const fs = require('fs'); new Function(fs.readFileSync(0, 'utf8'));");

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start node to validate JavaScript syntax.");

        process.StandardInput.Write(jsSource);
        process.StandardInput.Close();

        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(15000), $"Node syntax check timed out for {assetName}.");
        Assert.True(
            process.ExitCode == 0,
            $"JavaScript syntax check failed for {assetName} (exit {process.ExitCode}): {stderr} {stdout}");
    }

    private sealed class FamilyWebAppFixture : IAsyncDisposable
    {
        public WebApplication App { get; }
        public HttpClient Http { get; }

        private FamilyWebAppFixture(WebApplication app, HttpClient http)
        {
            App = app;
            Http = http;
        }

        public static async Task<FamilyWebAppFixture> StartAsync()
        {
            var clock = new SecurityTestClock();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<IClock>(clock);
            builder.Services.AddSingleton<ISecretStore>(new TestSecretStore());
            builder.Services.AddSingleton<INonceStore>(new NonceStore(clock));
            builder.Services.AddSingleton<IRequestAuthenticator, RequestAuthenticator>();
            builder.Services.AddSingleton<ISecurityAudit, NullSecurityAudit>();
            builder.Services.AddSingleton(new LockManager(
                clock,
                new InMemoryStore(),
                new AccountEnforcementSettings(),
                new NoOpAccountManager()));

            var app = builder.Build();
            app.UseRouting();
            app.UseMiddleware<AuthenticationMiddleware>();
            app.MapFocusLockApi();
            app.MapFocusLockWebApp(enabled: true);
            await app.StartAsync();

            return new FamilyWebAppFixture(app, app.GetTestClient());
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await App.DisposeAsync();
        }

        private sealed class InMemoryStore : ILockStateStore
        {
            private LockState state = LockState.Unlocked;
            public Task<LockState> LoadAsync(CancellationToken ct) => Task.FromResult(state);
            public Task SaveAsync(LockState newState, CancellationToken ct) { state = newState; return Task.CompletedTask; }
        }

        private sealed class NoOpAccountManager : IAccountManager
        {
            public AccountDetails GetTargetAccount() => new("FocusLockTest", "S-1-5-21-1-2-3-1001", true, true, false, false, false);
            public IReadOnlyList<AccountSession> GetInteractiveSessions() => [];
            public void DisableTarget(string expectedSid) { }
            public void EnableTarget(string expectedSid) { }
            public void LogOffTargetSession(int sessionId, string expectedSid) { }
        }
    }
}
