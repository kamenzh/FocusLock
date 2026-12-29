using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using FocusLock.Client;
using FocusLock.Security;
using LockService;
using LockService.Policies;
using LockService.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shared;
using Xunit;

namespace LockService.Tests;

public sealed class FamilyAuthAndPairingTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task CreateMemberAndRedeemPairingCodeOnceSucceedsAndSecondRedemptionFails()
    {
        var clock = new SecurityTestClock();
        using var store = new FamilyMemberStore(clock);

        var invite = await store.CreateMemberAsync("Mom's Phone", "parent");
        Assert.Equal("Mom's Phone", invite.Member.DisplayName);
        Assert.Equal(FamilyRoles.Parent, invite.Member.Role);
        Assert.False(invite.Member.Revoked);
        Assert.Equal(clock.UtcNow.AddMinutes(5), invite.ExpiresUtc);
        Assert.Matches(new Regex("^FL-[ABCDEFGHJKLMNPQRSTUVWXYZ23456789]{4}-[ABCDEFGHJKLMNPQRSTUVWXYZ23456789]{4}$"), invite.PairingCode);
        Assert.Equal($"/app?pair={invite.PairingCode}", invite.PairPath);

        // First redemption succeeds (also accepts lowercase with whitespace).
        var first = await store.RedeemPairingCodeAsync($"  {invite.PairingCode.ToLowerInvariant()}  ");
        Assert.NotNull(first);
        Assert.Equal(invite.Member.Id, first!.MemberId);
        Assert.Equal("Mom's Phone", first.DisplayName);
        Assert.Equal(FamilyRoles.Parent, first.Role);
        Assert.Equal(Environment.MachineName, first.MachineName);
        Assert.Equal(32, Convert.FromBase64String(first.SecretBase64).Length);

        // Second redemption of the exact same code MUST fail (single-use burned atomically).
        var second = await store.RedeemPairingCodeAsync(invite.PairingCode);
        Assert.Null(second);

        // Verify the same single-use guarantee over HTTP POST /api/family/pair.
        await using var f = await FamilyApiFixture.StartAsync();
        var httpInvite = await f.MasterClient.CreateFamilyMemberAsync("Dad's Phone", FamilyRoles.Locker);
        var pairOk = await f.PairAsync(httpInvite.PairingCode);
        Assert.Equal(HttpStatusCode.OK, pairOk.StatusCode);
        Assert.Equal("no-store", pairOk.Headers.CacheControl?.ToString());
        var pairedDto = await pairOk.Content.ReadFromJsonAsync<PairFamilyDeviceResponse>(WebJson);
        Assert.NotNull(pairedDto);
        Assert.Equal(httpInvite.Member.Id, pairedDto!.MemberId);

        var pairReplay = await f.PairAsync(httpInvite.PairingCode);
        Assert.Equal(HttpStatusCode.Unauthorized, pairReplay.StatusCode);
        var error = await pairReplay.Content.ReadFromJsonAsync<ApiResult>(WebJson);
        Assert.NotNull(error);
        Assert.False(error!.Success);
    }

    [Fact]
    public async Task ExpiredPairingCodeIsRejectedAfterFiveMinutes()
    {
        await using var f = await FamilyApiFixture.StartAsync();

        var invite1 = await f.MasterClient.CreateFamilyMemberAsync("Boundary Member", FamilyRoles.Locker);
        var invite2 = await f.MasterClient.CreateFamilyMemberAsync("Expired Member", FamilyRoles.Parent);

        // At exactly +5 minutes, clock.UtcNow <= expiresUtc is still valid.
        f.Clock.UtcNow += TimeSpan.FromMinutes(5);
        using (var boundaryResponse = await f.PairAsync(invite1.PairingCode))
        {
            Assert.Equal(HttpStatusCode.OK, boundaryResponse.StatusCode);
        }

        // At +6 minutes total (past 5-minute TTL), code must be rejected both in store and over HTTP.
        f.Clock.UtcNow += TimeSpan.FromMinutes(1);
        Assert.Null(await f.FamilyStore.RedeemPairingCodeAsync(invite2.PairingCode));

        var invite3 = await f.MasterClient.CreateFamilyMemberAsync("Expired Http Member", FamilyRoles.Locker);
        f.Clock.UtcNow += TimeSpan.FromMinutes(6);
        using var expiredResponse = await f.PairAsync(invite3.PairingCode);
        Assert.Equal(HttpStatusCode.Unauthorized, expiredResponse.StatusCode);
    }

    [Fact]
    public async Task EndToEndRbacEnforcesLockerParentAndAdminPermissionsWithSignedResponses()
    {
        await using var f = await FamilyApiFixture.StartAsync();

        // Create and pair one member of each role.
        var lockerPair = await f.CreateAndPairAsync("Older Sibling", FamilyRoles.Locker);
        var parentPair = await f.CreateAndPairAsync("Mom", FamilyRoles.Parent);
        var adminPair = await f.CreateAndPairAsync("Dad Admin", FamilyRoles.Admin);

        var lockerClient = f.CreateMemberClient(lockerPair);
        var parentClient = f.CreateMemberClient(parentPair);
        var adminClient = f.CreateMemberClient(adminPair);

        var sampleSchedule = new SchedulePolicyConfig(false, "UTC", []);
        var sampleQuota = new DailyQuotaConfig(false, 60, 120, "UTC");

        // --- LOCKER ---
        Assert.False((await lockerClient.GetStatusAsync()).Locked);
        Assert.NotNull(await lockerClient.GetScheduleAsync());
        Assert.NotNull(await lockerClient.GetQuotaAsync());
        Assert.True((await lockerClient.LockAsync(10)).Locked);
        Assert.True((await lockerClient.ExtendLockAsync(5)).Locked);

        await AssertForbiddenAsync(() => lockerClient.UnlockAsync());
        await AssertForbiddenAsync(() => lockerClient.GrantBonusAsync(15));
        await AssertForbiddenAsync(() => lockerClient.SaveScheduleAsync(sampleSchedule));
        await AssertForbiddenAsync(() => lockerClient.SaveQuotaAsync(sampleQuota));
        await AssertForbiddenAsync(() => lockerClient.GetAuditAsync());
        await AssertForbiddenAsync(() => lockerClient.GetFamilyMembersAsync());

        // Verify the 403 Forbidden response is authentically HMAC-signed with the Locker's own key and audited!
        var lockerKey = Convert.FromBase64String(lockerPair.SecretBase64);
        var nonce = RequestSigning.NewNonce();
        using (var rawUnlock = f.SignedRequest("POST", "/api/unlock", [], lockerKey, lockerPair.MemberId, nonce))
        using (var forbiddenResp = await f.Http.SendAsync(rawUnlock))
        {
            Assert.Equal(HttpStatusCode.Forbidden, forbiddenResp.StatusCode);
            var bodyBytes = await forbiddenResp.Content.ReadAsByteArrayAsync();
            var sigHeader = Assert.Single(forbiddenResp.Headers.GetValues(RequestSigning.ResponseSignatureHeader));
            var expectedSig = Convert.ToBase64String(RequestSigning.SignResponse(lockerKey, 403, nonce, bodyBytes));
            Assert.Equal(expectedSig, sigHeader);

            var apiResult = JsonSerializer.Deserialize<ApiResult>(bodyBytes, WebJson);
            Assert.NotNull(apiResult);
            Assert.False(apiResult!.Success);
            Assert.Equal("Role 'Locker' is not permitted to perform this action.", apiResult.Message);
            Assert.Contains((SecurityEvent.AuthenticationRejected, "Forbidden:Locker"), f.Audit.Records);
        }

        // --- PARENT ---
        Assert.True((await parentClient.GetStatusAsync()).Locked);
        Assert.False((await parentClient.UnlockAsync()).Locked);
        Assert.True((await parentClient.LockAsync(15)).Locked);
        Assert.True((await parentClient.ExtendLockAsync(5)).Locked);
        Assert.False((await parentClient.UnlockAsync()).Locked);
        var quotaAfterBonus = await parentClient.GrantBonusAsync(15);
        Assert.Equal(15, quotaAfterBonus.Today.BonusMinutesToday);
        var auditLog = await parentClient.GetAuditAsync();
        Assert.True(auditLog.ChainValid);

        await AssertForbiddenAsync(() => parentClient.SaveScheduleAsync(sampleSchedule));
        await AssertForbiddenAsync(() => parentClient.SaveQuotaAsync(sampleQuota));
        await AssertForbiddenAsync(() => parentClient.GetFamilyMembersAsync());

        // --- ADMIN MEMBER ---
        Assert.NotNull(await adminClient.SaveScheduleAsync(sampleSchedule));
        Assert.NotNull(await adminClient.SaveQuotaAsync(sampleQuota));
        var list = await adminClient.GetFamilyMembersAsync();
        Assert.Equal(3, list.Members.Count);
        Assert.True(list.FamilyPortalEnabled);
        Assert.Equal(42833, list.FamilyHttpsPort);
        Assert.False(string.IsNullOrWhiteSpace(list.SuggestedHost));

        var createdByAdmin = await adminClient.CreateFamilyMemberAsync("Grandma", FamilyRoles.Locker);
        Assert.Equal("Grandma", createdByAdmin.Member.DisplayName);
        var revokeResult = await adminClient.RevokeFamilyMemberAsync(createdByAdmin.Member.Id);
        Assert.True(revokeResult.Success);
        Assert.Equal("Family member revoked.", revokeResult.Message);

        // Verify LastSeenUtc was populated for active family members who authenticated.
        var refreshedList = await f.MasterClient.GetFamilyMembersAsync();
        var lockerDto = Assert.Single(refreshedList.Members, m => m.Id == lockerPair.MemberId);
        Assert.NotNull(lockerDto.LastSeenUtc);
    }

    [Fact]
    public async Task RevokingMemberImmediatelyInvalidatesSignedRequestsAndPendingInvites()
    {
        await using var f = await FamilyApiFixture.StartAsync();

        var pair = await f.CreateAndPairAsync("Uncle Bob", FamilyRoles.Parent);
        var client = f.CreateMemberClient(pair);
        Assert.False((await client.GetStatusAsync()).Locked);

        // Revoke active member via master admin.
        var revoked = await f.MasterClient.RevokeFamilyMemberAsync(pair.MemberId);
        Assert.True(revoked.Success);

        // Immediate next signed request MUST fail with 401 Unauthorized.
        var ex = await Assert.ThrowsAsync<FocusLockApiException>(() => client.GetStatusAsync());
        Assert.Equal(ApiFailureKind.Authentication, ex.Kind);
        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);

        // Revoking a member with an unredeemed pairing code also invalidates the pairing code.
        var pendingInvite = await f.MasterClient.CreateFamilyMemberAsync("Pending Guest", FamilyRoles.Locker);
        await f.MasterClient.RevokeFamilyMemberAsync(pendingInvite.Member.Id);
        using var pairResp = await f.PairAsync(pendingInvite.PairingCode);
        Assert.Equal(HttpStatusCode.Unauthorized, pairResp.StatusCode);

        // Revoking an unknown member returns 404 Not Found.
        var notFound = await Assert.ThrowsAsync<FocusLockApiException>(() =>
            f.MasterClient.RevokeFamilyMemberAsync("fm_does_not_exist"));
        Assert.Equal(ApiFailureKind.Api, notFound.Kind);
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
    }

    [Fact]
    public async Task ReissuingInviteRotatesMemberKeyInvalidatingOldKeyAndEnablingNewKey()
    {
        await using var f = await FamilyApiFixture.StartAsync();

        var oldPair = await f.CreateAndPairAsync("Phone Rotate", FamilyRoles.Parent);
        var oldClient = f.CreateMemberClient(oldPair);
        Assert.False((await oldClient.GetStatusAsync()).Locked);

        // Re-issue invite -> rotates 32-byte key immediately.
        var rotatedInvite = await f.MasterClient.ReissueFamilyInviteAsync(oldPair.MemberId);
        Assert.Equal(oldPair.MemberId, rotatedInvite.Member.Id);

        // Old key MUST immediately fail with 401 Unauthorized.
        var oldEx = await Assert.ThrowsAsync<FocusLockApiException>(() => oldClient.GetStatusAsync());
        Assert.Equal(ApiFailureKind.Authentication, oldEx.Kind);
        Assert.Equal(HttpStatusCode.Unauthorized, oldEx.StatusCode);

        // Redeem new pairing code -> receives new key which works with 200 OK.
        using var newPairResp = await f.PairAsync(rotatedInvite.PairingCode);
        Assert.Equal(HttpStatusCode.OK, newPairResp.StatusCode);
        var newPair = (await newPairResp.Content.ReadFromJsonAsync<PairFamilyDeviceResponse>(WebJson))!;
        Assert.NotEqual(oldPair.SecretBase64, newPair.SecretBase64);

        var newClient = f.CreateMemberClient(newPair);
        Assert.False((await newClient.GetStatusAsync()).Locked);

        // Re-issuing invite for a revoked member returns 404.
        await f.MasterClient.RevokeFamilyMemberAsync(oldPair.MemberId);
        var revokedReissue = await Assert.ThrowsAsync<FocusLockApiException>(() =>
            f.MasterClient.ReissueFamilyInviteAsync(oldPair.MemberId));
        Assert.Equal(HttpStatusCode.NotFound, revokedReissue.StatusCode);
    }

    [Fact]
    public async Task DpapiPersistenceRoundTripsMembersWithoutPlaintextKeyOnDisk()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = new TempDir();
        var registryPath = Path.Combine(temp.Path, "family-members.dat");
        var clock = new SecurityTestClock();

        string activeMemberId;
        string revokedMemberId;
        string activeKeyBase64;

        using (var store = new FamilyMemberStore(clock, registryPath, DataProtectionScope.CurrentUser))
        {
            var invite1 = await store.CreateMemberAsync("Alice", FamilyRoles.Parent);
            var pair1 = await store.RedeemPairingCodeAsync(invite1.PairingCode);
            Assert.NotNull(pair1);
            activeMemberId = pair1!.MemberId;
            activeKeyBase64 = pair1.SecretBase64;

            var invite2 = await store.CreateMemberAsync("Bob", FamilyRoles.Locker);
            revokedMemberId = invite2.Member.Id;
            Assert.True(await store.RevokeMemberAsync(revokedMemberId));

            clock.UtcNow += TimeSpan.FromMinutes(2);
            await store.RecordLastSeenAsync(activeMemberId);
        }

        Assert.True(File.Exists(registryPath));
        var rawFileBytes = await File.ReadAllBytesAsync(registryPath);
        var rawAscii = Encoding.UTF8.GetString(rawFileBytes);
        Assert.DoesNotContain(activeKeyBase64, rawAscii, StringComparison.Ordinal);
        Assert.DoesNotContain("Alice", rawAscii, StringComparison.Ordinal);
        Assert.DoesNotContain(activeMemberId, rawAscii, StringComparison.Ordinal);

        // Reload in a brand-new FamilyMemberStore instance.
        using (var reloaded = new FamilyMemberStore(clock, registryPath, DataProtectionScope.CurrentUser))
        {
            var members = await reloaded.ListMembersAsync();
            Assert.Equal(2, members.Count);

            var alice = Assert.Single(members, m => m.Id == activeMemberId);
            Assert.Equal("Alice", alice.DisplayName);
            Assert.Equal(FamilyRoles.Parent, alice.Role);
            Assert.False(alice.Revoked);
            Assert.Equal(clock.UtcNow, alice.LastSeenUtc);

            var bob = Assert.Single(members, m => m.Id == revokedMemberId);
            Assert.True(bob.Revoked);
            Assert.NotNull(bob.RevokedUtc);

            var resolvedAlice = await reloaded.TryResolveActiveMemberKeyAsync(activeMemberId);
            Assert.NotNull(resolvedAlice);
            Assert.Equal(activeKeyBase64, Convert.ToBase64String(resolvedAlice!.Value.Key));
            CryptographicOperations.ZeroMemory(resolvedAlice.Value.Key);

            Assert.Null(await reloaded.TryResolveActiveMemberKeyAsync(revokedMemberId));
        }
    }

    [Fact]
    public async Task StoreAndHttpEndpointsEnforceValidationLimitsAndHeaderHardening()
    {
        var clock = new SecurityTestClock();
        using var store = new FamilyMemberStore(clock);

        // Invalid names and roles.
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateMemberAsync("", FamilyRoles.Locker));
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateMemberAsync("   ", FamilyRoles.Locker));
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateMemberAsync(new string('A', 33), FamilyRoles.Locker));
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateMemberAsync("Bad\nName", FamilyRoles.Locker));
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateMemberAsync("Valid", "SuperAdmin"));

        // Duplicate active name rejected (case-insensitive), but allowed after revocation.
        var first = await store.CreateMemberAsync("DuplicateName", FamilyRoles.Locker);
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateMemberAsync("duplicatename", FamilyRoles.Parent));
        await store.RevokeMemberAsync(first.Member.Id);
        var reused = await store.CreateMemberAsync("duplicatename", FamilyRoles.Parent);
        Assert.Equal("duplicatename", reused.Member.DisplayName);

        // Max 25 active members enforced.
        for (var i = 1; i < FamilyMemberStore.MaxActiveMembers; i++)
        {
            await store.CreateMemberAsync($"Member {i}", FamilyRoles.Locker);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateMemberAsync("Member 26", FamilyRoles.Locker));

        // HTTP hardening checks.
        await using var f = await FamilyApiFixture.StartAsync();

        // Duplicate X-FocusLock-Member header -> 401.
        var pair = await f.CreateAndPairAsync("Header Test", FamilyRoles.Admin);
        var memberKey = Convert.FromBase64String(pair.SecretBase64);
        using (var dupReq = f.SignedRequest("GET", "/api/status", [], memberKey, pair.MemberId))
        {
            dupReq.Headers.Add(RequestSigning.MemberHeader, pair.MemberId);
            using var dupResp = await f.Http.SendAsync(dupReq);
            Assert.Equal(HttpStatusCode.Unauthorized, dupResp.StatusCode);
        }

        // Invalid characters in X-FocusLock-Member -> 401.
        using (var badIdReq = f.SignedRequest("GET", "/api/status", [], memberKey, "bad/id.."))
        using (var badIdResp = await f.Http.SendAsync(badIdReq))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, badIdResp.StatusCode);
        }

        // Unknown member ID -> generic 401 without leaking existence.
        using (var unknownReq = f.SignedRequest("GET", "/api/status", [], memberKey, "fm_unknown_0123456789"))
        using (var unknownResp = await f.Http.SendAsync(unknownReq))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unknownResp.StatusCode);
            Assert.Equal(new ApiResult(false, "Authentication failed."), await unknownResp.Content.ReadFromJsonAsync<ApiResult>(WebJson));
        }

        // POST /api/family/pair rejects query string, oversized body (>512 bytes), and unmapped JSON properties.
        using (var qsReq = new HttpRequestMessage(HttpMethod.Post, "/api/family/pair?extra=1")
        {
            Content = new StringContent("""{"pairingCode":"FL-AAAA-BBBB"}""", Encoding.UTF8, "application/json")
        })
        using (var qsResp = await f.Http.SendAsync(qsReq))
        {
            Assert.Equal(HttpStatusCode.BadRequest, qsResp.StatusCode);
        }

        var oversizedPayload = "{\"pairingCode\":\"" + new string('A', 600) + "\"}";
        using (var bigReq = new HttpRequestMessage(HttpMethod.Post, "/api/family/pair")
        {
            Content = new StringContent(oversizedPayload, Encoding.UTF8, "application/json")
        })
        using (var bigResp = await f.Http.SendAsync(bigReq))
        {
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, bigResp.StatusCode);
        }

        using (var extraPropReq = new HttpRequestMessage(HttpMethod.Post, "/api/family/pair")
        {
            Content = new StringContent("""{"pairingCode":"FL-AAAA-BBBB","role":"Admin"}""", Encoding.UTF8, "application/json")
        })
        using (var extraPropResp = await f.Http.SendAsync(extraPropReq))
        {
            Assert.Equal(HttpStatusCode.BadRequest, extraPropResp.StatusCode);
        }
    }

    [Fact]
    public async Task FocusLockApiClientRejectsUnsignedOrTampered403AndAcceptsSigned403AsApiFailure()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var secrets = new StaticKeySecretStore(key);
        var clock = new SecurityTestClock();

        // 1. Unsigned forged 403 -> MUST throw ApiFailureKind.Authentication (never trust forged message).
        using (var unsignedHttp = new HttpClient(new StubHttpHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"success":false,"message":"Forged 403 message"}""", Encoding.UTF8, "application/json")
            };
            return resp;
        }))
        { BaseAddress = new Uri("http://localhost") })
        {
            var client = new FocusLockApiClient(unsignedHttp, secrets, () => clock.UtcNow, memberId: "fm_test");
            var ex = await Assert.ThrowsAsync<FocusLockApiException>(() => client.UnlockAsync());
            Assert.Equal(ApiFailureKind.Authentication, ex.Kind);
            Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
            Assert.DoesNotContain("Forged 403", ex.Message, StringComparison.Ordinal);
        }

        // 2. Tampered signature on 403 -> MUST throw ApiFailureKind.Authentication.
        using (var badSigHttp = new HttpClient(new StubHttpHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"success":false,"message":"Tampered 403"}""", Encoding.UTF8, "application/json")
            };
            resp.Headers.Add(RequestSigning.ResponseSignatureHeader, Convert.ToBase64String(new byte[32]));
            return resp;
        }))
        { BaseAddress = new Uri("http://localhost") })
        {
            var client = new FocusLockApiClient(badSigHttp, secrets, () => clock.UtcNow, memberId: "fm_test");
            var ex = await Assert.ThrowsAsync<FocusLockApiException>(() => client.UnlockAsync());
            Assert.Equal(ApiFailureKind.Authentication, ex.Kind);
            Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
        }

        // 3. Validly HMAC-signed 403 -> MUST throw ApiFailureKind.Api with StatusCode.Forbidden and verified message.
        using (var signedHttp = new HttpClient(new StubHttpHandler(req =>
        {
            var nonce = Assert.Single(req.Headers.GetValues(RequestSigning.NonceHeader));
            var bodyBytes = Encoding.UTF8.GetBytes("""{"success":false,"message":"Role 'Locker' is not permitted to perform this action."}""");
            var sig = Convert.ToBase64String(RequestSigning.SignResponse(key, 403, nonce, bodyBytes));
            var resp = new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new ByteArrayContent(bodyBytes)
            };
            resp.Content.Headers.ContentType = new("application/json");
            resp.Headers.Add(RequestSigning.ResponseSignatureHeader, sig);
            return resp;
        }))
        { BaseAddress = new Uri("http://localhost") })
        {
            var client = new FocusLockApiClient(signedHttp, secrets, () => clock.UtcNow, memberId: "fm_test");
            var ex = await Assert.ThrowsAsync<FocusLockApiException>(() => client.UnlockAsync());
            Assert.Equal(ApiFailureKind.Api, ex.Kind);
            Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
            Assert.Equal("Role 'Locker' is not permitted to perform this action.", ex.Message);
        }
    }

    [Fact]
    public async Task LockerRoleCannotShortenPendingAdminGraceLockViaLockAsync()
    {
        await using var f = await FamilyApiFixture.StartAsync(gracePeriodSeconds: 60, activeTargetSession: true);
        var lockerPair = await f.CreateAndPairAsync("Sibling Locker", FamilyRoles.Locker);
        var lockerClient = f.CreateMemberClient(lockerPair);

        // Admin starts a 120-minute lock with a 60s grace countdown.
        var adminGrace = await f.MasterClient.LockAsync(120, immediate: false);
        Assert.True(adminGrace.GraceWarningActive);
        Assert.Equal(60, adminGrace.GraceRemainingSeconds);

        // Locker attempts to overwrite/shorten the pending grace lock to 1 minute (non-immediate).
        f.Clock.UtcNow += TimeSpan.FromSeconds(15);
        var lockerGrace = await lockerClient.LockAsync(1, immediate: false);
        Assert.True(lockerGrace.GraceWarningActive);
        Assert.Equal(45, lockerGrace.GraceRemainingSeconds);

        // Advance past grace and reconcile -> full 120 minutes MUST be enforced, NOT 1 minute!
        f.Clock.UtcNow += TimeSpan.FromSeconds(45);
        await f.Manager.ReconcileAsync();
        var enforced = await f.MasterClient.GetStatusAsync();
        Assert.True(enforced.Locked);
        Assert.False(enforced.GraceWarningActive);
        Assert.Equal(f.Clock.UtcNow.AddMinutes(120), enforced.LockUntilUtc);

        // Reset and verify Locker also cannot shorten a pending 120m grace lock via immediate: true!
        await f.MasterClient.UnlockAsync();
        var adminGrace2 = await f.MasterClient.LockAsync(120, immediate: false);
        Assert.True(adminGrace2.GraceWarningActive);

        var lockerImmediate = await lockerClient.LockAsync(1, immediate: true);
        Assert.True(lockerImmediate.Locked);
        Assert.False(lockerImmediate.GraceWarningActive);
        Assert.Equal(f.Clock.UtcNow.AddMinutes(120), lockerImmediate.LockUntilUtc);
    }

    [Fact]
    public async Task PublicCaCertificateEndpointServesCaWhenEnabledAndReturns404Otherwise()
    {
        using var temp = new TempDir();
        using var rsa = RSA.Create(2048);
        var caReq = new CertificateRequest("CN=FocusLock Test Root CA", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var caCert = caReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        var expectedDer = caCert.Export(X509ContentType.Cert);

        var caDerPath = Path.Combine(temp.Path, "focuslock-ca.cer");
        await File.WriteAllBytesAsync(caDerPath, expectedDer);

        var caPemPath = Path.Combine(temp.Path, "focuslock-ca.pem");
        await File.WriteAllTextAsync(caPemPath, caCert.ExportCertificatePem());

        var invalidCertPath = Path.Combine(temp.Path, "invalid-ca.cer");
        await File.WriteAllTextAsync(invalidCertPath, "-----BEGIN CERTIFICATE-----\nTESTCA\n-----END CERTIFICATE-----\n");

        var pfxPath = Path.Combine(temp.Path, "private-key.pfx");
        await File.WriteAllBytesAsync(pfxPath, caCert.Export(X509ContentType.Pfx, "test-secret"));

        // Enabled + valid DER CA file -> 200 with exact security headers and public DER bytes.
        await using (var enabledHost = await FamilyApiFixture.StartAsync(new LanSecuritySettings
        {
            Enabled = true,
            WebAppEnabled = true,
            TrustedClientCaPath = caDerPath,
            FamilyPortalEnabled = true,
            FamilyHttpsPort = 42833
        }))
        {
            using var resp = await enabledHost.Http.GetAsync("/app/ca.cer");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal("application/x-x509-ca-cert", resp.Content.Headers.ContentType?.MediaType);
            Assert.Equal("attachment; filename=\"focuslock-ca.cer\"", Assert.Single(resp.Content.Headers.GetValues("Content-Disposition")));
            Assert.Equal("nosniff", Assert.Single(resp.Headers.GetValues("X-Content-Type-Options")));
            Assert.Equal("DENY", Assert.Single(resp.Headers.GetValues("X-Frame-Options")));
            Assert.Equal("no-referrer", Assert.Single(resp.Headers.GetValues("Referrer-Policy")));
            Assert.Equal(expectedDer, await resp.Content.ReadAsByteArrayAsync());
        }

        // Enabled + PEM CA file -> 200 re-exported strictly as public DER X.509 bytes.
        await using (var pemHost = await FamilyApiFixture.StartAsync(new LanSecuritySettings
        {
            Enabled = true,
            WebAppEnabled = true,
            TrustedClientCaPath = caPemPath
        }))
        {
            using var resp = await pemHost.Http.GetAsync("/app/ca.cer");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal(expectedDer, await resp.Content.ReadAsByteArrayAsync());
        }

        // Lan.Enabled = false (even when WebAppEnabled = true) -> 404.
        await using (var lanDisabledHost = await FamilyApiFixture.StartAsync(new LanSecuritySettings
        {
            Enabled = false,
            WebAppEnabled = true,
            TrustedClientCaPath = caDerPath
        }))
        {
            using var resp = await lanDisabledHost.Http.GetAsync("/app/ca.cer");
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }

        // WebAppEnabled = false -> 404.
        await using (var disabledHost = await FamilyApiFixture.StartAsync(new LanSecuritySettings
        {
            Enabled = true,
            WebAppEnabled = false,
            TrustedClientCaPath = caDerPath
        }))
        {
            using var resp = await disabledHost.Http.GetAsync("/app/ca.cer");
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }

        // Missing CA file -> 404.
        await using (var missingCaHost = await FamilyApiFixture.StartAsync(new LanSecuritySettings
        {
            Enabled = true,
            WebAppEnabled = true,
            TrustedClientCaPath = Path.Combine(temp.Path, "does-not-exist.cer")
        }))
        {
            using var resp = await missingCaHost.Http.GetAsync("/app/ca.cer");
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }

        // Invalid/non-certificate file -> 404.
        await using (var invalidHost = await FamilyApiFixture.StartAsync(new LanSecuritySettings
        {
            Enabled = true,
            WebAppEnabled = true,
            TrustedClientCaPath = invalidCertPath
        }))
        {
            using var resp = await invalidHost.Http.GetAsync("/app/ca.cer");
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }

        // PFX containing a private key -> 404 (never leaks private key material).
        await using (var pfxHost = await FamilyApiFixture.StartAsync(new LanSecuritySettings
        {
            Enabled = true,
            WebAppEnabled = true,
            TrustedClientCaPath = pfxPath
        }))
        {
            using var resp = await pfxHost.Http.GetAsync("/app/ca.cer");
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }

        // Rate limiting is applied to /app/ca.cer -> 429 after permit limit is exceeded.
        await using (var rateLimitedHost = await FamilyApiFixture.StartAsync(
            new LanSecuritySettings
            {
                Enabled = true,
                WebAppEnabled = true,
                TrustedClientCaPath = caDerPath
            },
            rateLimitPermitLimit: 2))
        {
            using var r1 = await rateLimitedHost.Http.GetAsync("/app/ca.cer");
            using var r2 = await rateLimitedHost.Http.GetAsync("/app/ca.cer");
            using var r3 = await rateLimitedHost.Http.GetAsync("/app/ca.cer");
            Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
            Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
            Assert.Equal(HttpStatusCode.TooManyRequests, r3.StatusCode);
        }
    }

    [Fact]
    public async Task LanSecuritySettingsValidatesFamilyHttpsPortAndKestrelBindsBothPorts()
    {
        var defaults = new LanSecuritySettings();
        Assert.False(defaults.FamilyPortalEnabled);
        Assert.Equal(42833, defaults.FamilyHttpsPort);

        using var temp = new TempDir();
        var serverPfx = Path.Combine(temp.Path, "server.pfx");
        var caCer = Path.Combine(temp.Path, "ca.cer");
        var password = "FocusLock-Family-Test-Password!";

        var now = DateTimeOffset.UtcNow;
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var selfSigned = req.CreateSelfSigned(now.AddDays(-1), now.AddDays(30));
        await File.WriteAllBytesAsync(serverPfx, selfSigned.Export(X509ContentType.Pfx, password));
        await File.WriteAllBytesAsync(caCer, selfSigned.Export(X509ContentType.Cert));

        // Same port as HttpsPort -> rejected.
        var samePort = new LanSecuritySettings
        {
            Enabled = true,
            HttpsPort = 42832,
            FamilyPortalEnabled = true,
            FamilyHttpsPort = 42832,
            ServerCertificatePath = serverPfx,
            TrustedClientCaPath = caCer
        };
        Assert.Throws<InvalidOperationException>(() => samePort.Validate());

        // Out-of-range FamilyHttpsPort -> rejected.
        foreach (var badPort in new[] { 0, -1, 65536 })
        {
            var invalid = new LanSecuritySettings
            {
                Enabled = true,
                HttpsPort = 42832,
                FamilyPortalEnabled = true,
                FamilyHttpsPort = badPort,
                ServerCertificatePath = serverPfx,
                TrustedClientCaPath = caCer
            };
            Assert.Throws<InvalidOperationException>(() => invalid.Validate());
        }

        // Valid distinct port -> validates and configures Kestrel with both HTTPS endpoints.
        var valid = new LanSecuritySettings
        {
            Enabled = true,
            ListenAddress = "127.0.0.1",
            HttpsPort = 42894,
            FamilyPortalEnabled = true,
            FamilyHttpsPort = 42895,
            ServerCertificatePath = serverPfx,
            ServerCertificatePassword = password,
            TrustedClientCaPath = caCer,
            RequireClientCertificate = true
        };
        valid.Validate();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
            LanKestrelConfigurator.ConfigureLanEndpoint(options, valid, NullLogger.Instance));
        await using var app = builder.Build();
        _ = app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value;
    }

    [Fact]
    public void FirewallScriptWithFamilyPortParsesCleanlyInWindowsPowerShell51()
    {
        var repoRoot = FindRepoRoot();
        var scriptPath = Path.Combine(repoRoot, "scripts", "Set-FocusLockFirewall.ps1");
        Assert.True(File.Exists(scriptPath));

        var content = File.ReadAllText(scriptPath);
        Assert.Contains("$FamilyPort", content, StringComparison.Ordinal);
        Assert.Contains("FocusLock-LAN-Family-HTTPS-Private", content, StringComparison.Ordinal);

        // Disable and Status must unconditionally check/remove $familyRuleId regardless of -FamilyPort.
        var switchIdx = content.IndexOf("switch ($Action)", StringComparison.Ordinal);
        Assert.True(switchIdx > 0);
        var disableIdx = content.IndexOf("'Disable'", switchIdx, StringComparison.Ordinal);
        var statusIdx = content.IndexOf("'Status'", disableIdx, StringComparison.Ordinal);
        Assert.True(disableIdx > switchIdx && statusIdx > disableIdx);
        var disableBlock = content[disableIdx..statusIdx];
        var statusBlock = content[statusIdx..];
        Assert.Contains("Disable-FocusLockFirewallRule -Name $familyRuleId", disableBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("$FamilyPort", disableBlock, StringComparison.Ordinal);
        Assert.Contains("Show-FocusLockFirewallRuleStatus -Name $familyRuleId", statusBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("$FamilyPort", statusBlock, StringComparison.Ordinal);

        var escaped = scriptPath.Replace("'", "''", StringComparison.Ordinal);
        var command =
            "$tokens = $null; $errors = $null; " +
            $"[void][System.Management.Automation.Language.Parser]::ParseFile('{escaped}', [ref]$tokens, [ref]$errors); " +
            "if ($errors -and $errors.Count -gt 0) { $errors | ForEach-Object { [Console]::Error.WriteLine($_.ToString()) }; exit 1 }";

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(command);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start powershell.exe.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(15000), "PowerShell parser timed out.");
        Assert.True(process.ExitCode == 0, $"PowerShell 5.1 parse failed: {stderr} {stdout}");
    }

    private static async Task AssertForbiddenAsync(Func<Task> action)
    {
        var ex = await Assert.ThrowsAsync<FocusLockApiException>(action);
        Assert.Equal(ApiFailureKind.Api, ex.Kind);
        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "FocusLock.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate FocusLock.sln from test base directory.");
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "FocusLockFamilyTests_" + Guid.NewGuid().ToString("N"));

        public TempDir() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private sealed class StaticKeySecretStore(byte[] key) : ISecretStore
    {
        public Task<byte[]> ReadAsync(CancellationToken cancellationToken = default) => Task.FromResult(key.ToArray());
    }

    private sealed class FamilyApiFixture : IAsyncDisposable
    {
        public SecurityTestClock Clock { get; } = new();
        public TestSecretStore MasterSecrets { get; } = new();
        public FamilyMemberStore FamilyStore { get; }
        public CaptureAudit Audit { get; } = new();
        public WebApplication App { get; private set; } = null!;
        public HttpClient Http { get; private set; } = null!;
        public FocusLockApiClient MasterClient { get; private set; } = null!;
        public LockManager Manager { get; private set; } = null!;

        private FamilyApiFixture()
        {
            FamilyStore = new FamilyMemberStore(Clock);
        }

        public static async Task<FamilyApiFixture> StartAsync(
            LanSecuritySettings? lanSettings = null,
            int gracePeriodSeconds = 0,
            bool activeTargetSession = false,
            int? rateLimitPermitLimit = null)
        {
            var f = new FamilyApiFixture();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseTestServer();

            if (rateLimitPermitLimit is int limit)
            {
                builder.Services.AddRateLimiter(options =>
                {
                    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                    options.AddPolicy(ApiEndpoints.ProtectedApiRateLimitPolicy, _ =>
                        RateLimitPartition.GetFixedWindowLimiter("family-test", _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = limit,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0
                        }));
                    options.AddPolicy(FamilyApiEndpoints.FamilyPairRateLimitPolicy, _ =>
                        RateLimitPartition.GetFixedWindowLimiter("family-pair-test", _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = limit,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0
                        }));
                });
            }

            builder.Services.AddSingleton<IClock>(f.Clock);
            builder.Services.AddSingleton<ISecretStore>(f.MasterSecrets);
            builder.Services.AddSingleton<INonceStore>(new NonceStore(f.Clock));
            builder.Services.AddSingleton<IFamilyMemberStore>(f.FamilyStore);
            builder.Services.AddSingleton<IRequestAuthenticator, RequestAuthenticator>();
            builder.Services.AddSingleton<ISecurityAudit>(f.Audit);
            builder.Services.AddSingleton(lanSettings ?? new LanSecuritySettings
            {
                Enabled = true,
                FamilyPortalEnabled = true,
                FamilyHttpsPort = 42833,
                WebAppEnabled = true
            });

            var policyStore = new InMemoryPolicyStore();
            var usageTracker = new UsageTracker(policyStore);
            builder.Services.AddSingleton(usageTracker);
            f.Manager = new LockManager(
                f.Clock,
                new MemoryLockStateStore(),
                new AccountEnforcementSettings { Enabled = true, DryRun = false, TargetUsername = "FocusLockTest" },
                new FakeAccounts(activeTargetSession),
                audit: f.Audit,
                usage: usageTracker,
                gracePeriodSeconds: gracePeriodSeconds);
            builder.Services.AddSingleton(f.Manager);

            f.App = builder.Build();
            await f.Manager.InitializeAsync();
            f.App.UseRouting();
            if (rateLimitPermitLimit is not null)
            {
                f.App.UseRateLimiter();
            }
            f.App.UseMiddleware<AuthenticationMiddleware>();
            f.App.MapFocusLockApi();
            f.App.MapFocusLockFamilyApi();
            await f.App.StartAsync();

            f.Http = f.App.GetTestClient();
            f.MasterClient = new FocusLockApiClient(f.Http, f.MasterSecrets, () => f.Clock.UtcNow);
            return f;
        }

        public Task<HttpResponseMessage> PairAsync(string pairingCode) =>
            Http.PostAsJsonAsync("/api/family/pair", new PairFamilyDeviceRequest(pairingCode), WebJson);

        public async Task<PairFamilyDeviceResponse> CreateAndPairAsync(string displayName, string role)
        {
            var invite = await MasterClient.CreateFamilyMemberAsync(displayName, role);
            using var resp = await PairAsync(invite.PairingCode);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var paired = await resp.Content.ReadFromJsonAsync<PairFamilyDeviceResponse>(WebJson);
            Assert.NotNull(paired);
            return paired!;
        }

        public FocusLockApiClient CreateMemberClient(PairFamilyDeviceResponse paired) =>
            new(
                Http,
                new StaticKeySecretStore(Convert.FromBase64String(paired.SecretBase64)),
                () => Clock.UtcNow,
                memberId: paired.MemberId);

        public HttpRequestMessage SignedRequest(
            string method,
            string path,
            byte[] body,
            byte[] key,
            string? memberId,
            string? nonce = null)
        {
            nonce ??= RequestSigning.NewNonce();
            var timestamp = RequestSigning.Timestamp(Clock.UtcNow);
            var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (method is "POST" or "PUT")
            {
                request.Content = new ByteArrayContent(body);
                if (body.Length > 0)
                {
                    request.Content.Headers.ContentType = new("application/json");
                }
            }

            request.Headers.Add(RequestSigning.TimestampHeader, timestamp);
            request.Headers.Add(RequestSigning.NonceHeader, nonce);
            if (memberId is not null)
            {
                request.Headers.Add(RequestSigning.MemberHeader, memberId);
            }

            request.Headers.Add(
                RequestSigning.SignatureHeader,
                Convert.ToBase64String(RequestSigning.Sign(key, method, path, timestamp, nonce, body)));
            return request;
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await App.DisposeAsync();
            FamilyStore.Dispose();
        }
    }

    private sealed class CaptureAudit : ISecurityAudit
    {
        public List<(SecurityEvent Event, string? ReasonCode)> Records { get; } = [];
        public void Record(SecurityEvent kind, string? reasonCode = null) => Records.Add((kind, reasonCode));
    }

    private sealed class MemoryLockStateStore : ILockStateStore
    {
        private LockState state = LockState.Unlocked;
        public Task<LockState> LoadAsync(CancellationToken ct) => Task.FromResult(state);
        public Task SaveAsync(LockState newState, CancellationToken ct) { state = newState; return Task.CompletedTask; }
    }

    private sealed class FakeAccounts(bool hasActiveSession = false) : IAccountManager
    {
        private const string Sid = "S-1-5-21-1-2-3-1001";
        private bool enabled = true;
        public AccountDetails GetTargetAccount() => new("FocusLockTest", Sid, true, enabled, false, false, false);
        public IReadOnlyList<AccountSession> GetInteractiveSessions() =>
            hasActiveSession ? [new(4, Sid)] : [];
        public void DisableTarget(string expectedSid) => enabled = false;
        public void EnableTarget(string expectedSid) => enabled = true;
        public void LogOffTargetSession(int sessionId, string expectedSid) { }
    }
}
