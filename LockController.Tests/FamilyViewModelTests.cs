using System.Net;
using System.Windows.Media;
using FocusLock.Client;
using LockController.Services;
using LockController.ViewModels;
using Shared;
using Xunit;

namespace LockController.Tests;

public sealed class FamilyViewModelTests
{
    private static readonly DateTimeOffset BaseNow = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    private static (MainViewModel Vm, FakeFocusLockClient Client, FakeDialogService Dialog, FakeTimeProvider Clock, List<string> ClipboardWrites)
        CreateSut(ControllerSettings? settings = null, Func<ControllerProfile, IFocusLockClient>? resolver = null)
    {
        var client = new FakeFocusLockClient();
        var factory = new FakeFocusLockClientFactory(resolver ?? (_ => client));
        var dialog = new FakeDialogService();
        var theme = new FakeThemeService();
        var clock = new FakeTimeProvider(BaseNow);
        var clipboard = new List<string>();
        var cfg = settings ?? new ControllerSettings { Theme = "Dark" };
        var vm = new MainViewModel(cfg, factory, dialog, theme, clock, a => a(), text => clipboard.Add(text));
        return (vm, client, dialog, clock, clipboard);
    }

    [Fact]
    public void QrCodeRenderer_RenderMatrixAndCreateQrImage_ProducesCrispFrozenVectorDrawing()
    {
        const string payload = "https://192.168.1.42:42833/app?pair=FL-ABCD-EFGH";

        var matrix = QrCodeRenderer.RenderMatrix(payload);
        Assert.True(matrix.Length >= 21);
        Assert.All(matrix, row => Assert.Equal(matrix.Length, row.Length));
        Assert.Contains(matrix, row => row.Any(cell => cell));
        Assert.Contains(matrix, row => row.Any(cell => !cell));

        var image = QrCodeRenderer.CreateQrImage(payload);
        Assert.NotNull(image);
        Assert.True(image.IsFrozen);
        Assert.True(image.Width > 0);
        Assert.True(image.Height > 0);
        Assert.Equal(image.Width, image.Height);

        var group = Assert.IsType<DrawingGroup>(image.Drawing);
        Assert.Equal(2, group.Children.Count); // White background + black dark module geometry
    }

    [Fact]
    public async Task LoadAsync_LocalProfile_PopulatesMembersAndBuildsPhonePortalUrlFromSuggestedHost()
    {
        var (vm, client, _, _, clipboard) = CreateSut();
        client.OnGetFamilyMembers = _ => Task.FromResult(new FamilyMemberListResponse(
            Members:
            [
                new FamilyMemberDto("m-revoked", "Old Phone", FamilyRoles.Locker, BaseNow.AddDays(-5), BaseNow.AddDays(-2), Revoked: true, RevokedUtc: BaseNow.AddDays(-1)),
                new FamilyMemberDto("m-mom", "Mom", FamilyRoles.Parent, BaseNow.AddDays(-2), BaseNow.AddMinutes(-15), Revoked: false, RevokedUtc: null),
                new FamilyMemberDto("m-dad", "Dad", FamilyRoles.Admin, BaseNow.AddHours(-1), null, Revoked: false, RevokedUtc: null)
            ],
            FamilyPortalEnabled: true,
            FamilyHttpsPort: 42833,
            SuggestedHost: "192.168.1.42"));

        await vm.Family.LoadAsync();

        Assert.True(vm.Family.HasLoaded);
        Assert.True(vm.Family.FamilyPortalEnabled);
        Assert.Equal("Active", vm.Family.PortalBannerState);
        Assert.Equal("https://192.168.1.42:42833/app", vm.Family.PhonePortalUrl);
        Assert.Contains("https://192.168.1.42:42833/app", vm.Family.PortalBannerTitle);

        Assert.Equal(3, vm.Family.Members.Count);
        Assert.Equal(2, vm.Family.ActiveMemberCount);
        // Active members appear before revoked members, newest first within each group
        Assert.Equal("Dad", vm.Family.Members[0].DisplayName);
        Assert.Equal("Never", vm.Family.Members[0].LastSeenDisplay);
        Assert.Equal("Active", vm.Family.Members[0].StatusText);
        Assert.Equal("Mom", vm.Family.Members[1].DisplayName);
        Assert.Equal("15m ago", vm.Family.Members[1].LastSeenDisplay);
        Assert.Equal("Old Phone", vm.Family.Members[2].DisplayName);
        Assert.Equal("Revoked", vm.Family.Members[2].StatusText);
        Assert.False(vm.Family.Members[2].CanRevoke);

        vm.Family.CopyPhoneAppUrlCommand.Execute(null);
        Assert.Single(clipboard);
        Assert.Equal("https://192.168.1.42:42833/app", clipboard[0]);
    }

    [Fact]
    public async Task LoadAsync_LanProfile_UsesTargetHostnameOverSuggestedHostAndShowsDisabledNotice()
    {
        var settings = new ControllerSettings
        {
            ActiveProfileName = "Kids Desktop",
            Profiles =
            [
                new ControllerProfile
                {
                    Name = "Kids Desktop",
                    Transport = ControllerSettings.TransportLanMtls,
                    TargetHostname = "kids-pc.lan",
                    LanHttpsPort = 42832,
                    ClientCertificatePath = @"C:\certs\client.pfx",
                    ServerThumbprint = new string('A', 40),
                    SecretFile = @"C:\secrets\lan.dpapi"
                }
            ]
        };

        var (vm, client, _, _, _) = CreateSut(settings);
        client.OnGetFamilyMembers = _ => Task.FromResult(new FamilyMemberListResponse(
            Members: [],
            FamilyPortalEnabled: false,
            FamilyHttpsPort: 44443,
            SuggestedHost: "10.0.0.99"));

        await vm.Family.LoadAsync();

        Assert.False(vm.Family.FamilyPortalEnabled);
        Assert.Equal("Disabled", vm.Family.PortalBannerState);
        Assert.Contains("Lan:FamilyPortalEnabled", vm.Family.PortalBannerTitle);
        Assert.Equal("https://kids-pc.lan:44443/app", vm.Family.PhonePortalUrl);
    }

    [Fact]
    public async Task CreateMemberAsync_ValidatesNameGeneratesQrBuildsExactUrlAddsMemberAndTicksCountdown()
    {
        var (vm, client, _, clock, clipboard) = CreateSut();
        client.OnGetFamilyMembers = _ => Task.FromResult(new FamilyMemberListResponse(
            Members: [],
            FamilyPortalEnabled: true,
            FamilyHttpsPort: 42833,
            SuggestedHost: "192.168.1.77"));

        await vm.Family.LoadAsync();

        // Blank name rejected without calling API
        vm.Family.NewMemberName = "   ";
        await vm.Family.CreateMemberAsync();
        Assert.Empty(client.CreatedFamilyMembers);
        Assert.True(vm.Family.IsStatusError);
        Assert.False(vm.Family.HasActiveInvite);

        // Role descriptions match role selector
        vm.Family.SelectedRole = FamilyRoles.Locker;
        Assert.Contains("Lock & extend PC only", vm.Family.SelectedRoleDescription);
        vm.Family.SelectedRole = FamilyRoles.Admin;
        Assert.Contains("Full control", vm.Family.SelectedRoleDescription);
        vm.Family.SelectedRole = FamilyRoles.Parent;
        Assert.Contains("unlock", vm.Family.SelectedRoleDescription);

        // Create member -> generates frozen QR DrawingImage & exact pairing URL
        var expiresAt = BaseNow.AddMinutes(4).AddSeconds(52);
        client.OnCreateFamilyMember = (name, role, _) => Task.FromResult(new FamilyInviteResponse(
            new FamilyMemberDto("m-mom", name, role, BaseNow, null, false, null),
            PairingCode: "FL-7K2P-9Q4M",
            ExpiresUtc: expiresAt,
            PairPath: "/app?pair=FL-7K2P-9Q4M"));

        vm.Family.NewMemberName = "  Mom  ";
        vm.Family.SelectedRole = FamilyRoles.Parent;
        await vm.Family.CreateMemberAsync();

        Assert.Single(client.CreatedFamilyMembers);
        Assert.Equal(("Mom", FamilyRoles.Parent), client.CreatedFamilyMembers[0]);
        Assert.Equal("", vm.Family.NewMemberName);
        Assert.False(vm.Family.IsStatusError);

        Assert.True(vm.Family.HasActiveInvite);
        Assert.Equal("Mom", vm.Family.ActiveInviteMemberName);
        Assert.Equal(FamilyRoles.Parent, vm.Family.ActiveInviteRole);
        Assert.Equal("FL-7K2P-9Q4M", vm.Family.ActivePairingCode);
        Assert.Equal("https://192.168.1.77:42833/app?pair=FL-7K2P-9Q4M", vm.Family.ActivePairingUrl);
        Assert.NotNull(vm.Family.ActiveQrCodeImage);
        Assert.True(vm.Family.ActiveQrCodeImage!.IsFrozen);
        Assert.Equal("Expires in 04:52", vm.Family.ActiveInviteCountdownText);
        Assert.False(vm.Family.IsActiveInviteExpired);

        // Member added to roster immediately
        Assert.Single(vm.Family.Members);
        Assert.Equal("Mom", vm.Family.Members[0].DisplayName);

        // Copy link & copy code commands
        vm.Family.CopyPairingLinkCommand.Execute(null);
        vm.Family.CopyPairingCodeCommand.Execute(null);
        Assert.Equal(["https://192.168.1.77:42833/app?pair=FL-7K2P-9Q4M", "FL-7K2P-9Q4M"], clipboard);

        // Advance clock -> live countdown ticks down and expires cleanly
        clock.Advance(TimeSpan.FromSeconds(52));
        vm.UpdateCountdownTick();
        Assert.Equal("Expires in 04:00", vm.Family.ActiveInviteCountdownText);

        clock.Advance(TimeSpan.FromMinutes(4));
        vm.UpdateCountdownTick();
        Assert.True(vm.Family.IsActiveInviteExpired);
        Assert.Equal("Invite expired", vm.Family.ActiveInviteCountdownText);

        // Dismiss clears active QR card
        vm.Family.DismissInviteCommand.Execute(null);
        Assert.False(vm.Family.HasActiveInvite);
        Assert.Null(vm.Family.ActiveQrCodeImage);
    }

    [Fact]
    public async Task ReissueInviteAsync_UpdatesActiveQrCodeAndPairingCode()
    {
        var (vm, client, _, _, _) = CreateSut();
        var member = new FamilyMemberDto("m-sister", "Sister", FamilyRoles.Locker, BaseNow.AddDays(-1), BaseNow.AddMinutes(-5), false, null);
        client.OnGetFamilyMembers = _ => Task.FromResult(new FamilyMemberListResponse([member], true, 42833, "home-pc.local"));

        await vm.Family.LoadAsync();
        var row = Assert.Single(vm.Family.Members);

        client.OnReissueFamilyInvite = (id, _) => Task.FromResult(new FamilyInviteResponse(
            member,
            PairingCode: "FL-1111-2222",
            ExpiresUtc: BaseNow.AddMinutes(5),
            PairPath: "/app?pair=FL-1111-2222"));

        await vm.Family.ReissueInviteCommand.ExecuteAsync(row);
        var firstQr = vm.Family.ActiveQrCodeImage;

        Assert.Equal(["m-sister"], client.ReissuedFamilyMemberIds);
        Assert.True(vm.Family.HasActiveInvite);
        Assert.Equal("FL-1111-2222", vm.Family.ActivePairingCode);
        Assert.Equal("https://home-pc.local:42833/app?pair=FL-1111-2222", vm.Family.ActivePairingUrl);
        Assert.NotNull(firstQr);

        // Re-issue a second time -> rotates to a brand new code & QR image
        client.OnReissueFamilyInvite = (id, _) => Task.FromResult(new FamilyInviteResponse(
            member,
            PairingCode: "FL-3333-4444",
            ExpiresUtc: BaseNow.AddMinutes(5),
            PairPath: "/app?pair=FL-3333-4444"));

        await vm.Family.ReissueInviteCommand.ExecuteAsync(row);

        Assert.Equal("FL-3333-4444", vm.Family.ActivePairingCode);
        Assert.Equal("https://home-pc.local:42833/app?pair=FL-3333-4444", vm.Family.ActivePairingUrl);
        Assert.NotNull(vm.Family.ActiveQrCodeImage);
        Assert.NotSame(firstQr, vm.Family.ActiveQrCodeImage);
    }

    [Fact]
    public async Task RevokeMemberAsync_HonorsConfirmationCancelVsConfirmAndUpdatesRoster()
    {
        var (vm, client, dialog, _, _) = CreateSut();
        var momDto = new FamilyMemberDto("m-mom", "Mom", FamilyRoles.Parent, BaseNow.AddDays(-2), BaseNow.AddMinutes(-2), false, null);
        client.OnGetFamilyMembers = _ => Task.FromResult(new FamilyMemberListResponse([momDto], true, 42833, "192.168.1.50"));
        client.OnReissueFamilyInvite = (_, _) => Task.FromResult(new FamilyInviteResponse(
            momDto, "FL-AAAA-BBBB", BaseNow.AddMinutes(5), "/app?pair=FL-AAAA-BBBB"));

        await vm.Family.LoadAsync();
        var row = Assert.Single(vm.Family.Members);
        await vm.Family.ReissueInviteAsync(row);
        Assert.True(vm.Family.HasActiveInvite);

        // Cancel confirmation -> no API call, member remains active, invite remains visible
        dialog.RevokeConfirmationResult = false;
        await vm.Family.RevokeMemberCommand.ExecuteAsync(row);

        Assert.Single(dialog.RevokePrompts);
        Assert.Equal(("Mom", FamilyRoles.Parent), dialog.RevokePrompts[0]);
        Assert.Empty(client.RevokedFamilyMemberIds);
        Assert.False(vm.Family.Members[0].Revoked);
        Assert.True(vm.Family.HasActiveInvite);

        // Confirm revocation -> calls API, marks row revoked, and dismisses that member's active QR invite
        dialog.RevokeConfirmationResult = true;
        await vm.Family.RevokeMemberCommand.ExecuteAsync(row);

        Assert.Equal(2, dialog.RevokePrompts.Count);
        Assert.Equal(["m-mom"], client.RevokedFamilyMemberIds);
        Assert.True(vm.Family.Members[0].Revoked);
        Assert.Equal("Revoked", vm.Family.Members[0].StatusText);
        Assert.False(vm.Family.Members[0].CanRevoke);
        Assert.False(vm.Family.RevokeMemberCommand.CanExecute(vm.Family.Members[0]));
        Assert.False(vm.Family.HasActiveInvite);
        Assert.Null(vm.Family.ActiveQrCodeImage);
    }

    [Fact]
    public async Task SwitchProfile_ClearsActiveInviteAndQrAndReloadsFamilyOnTab4()
    {
        var clientA = new FakeFocusLockClient();
        var clientB = new FakeFocusLockClient();
        var settings = new ControllerSettings
        {
            ActiveProfileName = "Profile A",
            Profiles =
            [
                new ControllerProfile { Name = "Profile A", Transport = ControllerSettings.TransportNamedPipe, PipeName = "PipeA", SecretFile = @"C:\a.dpapi" },
                new ControllerProfile
                {
                    Name = "Profile B",
                    Transport = ControllerSettings.TransportLanMtls,
                    TargetHostname = "pc-b.local",
                    LanHttpsPort = 42832,
                    ClientCertificatePath = @"C:\certs\b.pfx",
                    ServerThumbprint = new string('B', 40),
                    SecretFile = @"C:\b.dpapi"
                }
            ]
        };

        var (vm, _, _, _, _) = CreateSut(settings, p => p.Name == "Profile A" ? clientA : clientB);

        var profileAFamilyLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        clientA.OnGetFamilyMembers = _ =>
        {
            profileAFamilyLoaded.TrySetResult();
            return Task.FromResult(new FamilyMemberListResponse(
                [new FamilyMemberDto("a-1", "Mom A", FamilyRoles.Parent, BaseNow.AddDays(-1), null, false, null)],
                FamilyPortalEnabled: true,
                FamilyHttpsPort: 42833,
                SuggestedHost: "192.168.1.10"));
        };
        clientA.OnCreateFamilyMember = (name, role, _) => Task.FromResult(new FamilyInviteResponse(
            new FamilyMemberDto("a-2", name, role, BaseNow, null, false, null),
            "FL-AAAA-1111",
            BaseNow.AddMinutes(5),
            "/app?pair=FL-AAAA-1111"));

        var profileBFamilyLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        clientB.OnGetFamilyMembers = _ =>
        {
            profileBFamilyLoaded.TrySetResult();
            return Task.FromResult(new FamilyMemberListResponse(
                [new FamilyMemberDto("b-1", "Dad B", FamilyRoles.Admin, BaseNow.AddHours(-2), BaseNow.AddMinutes(-1), false, null)],
                FamilyPortalEnabled: true,
                FamilyHttpsPort: 42899,
                SuggestedHost: "10.0.0.20"));
        };

        await vm.RefreshStatusAsync();
        // Selecting Tab 4 ("Family & Phones") triggers automatic load
        vm.SelectedTabIndex = 4;
        await profileAFamilyLoaded.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(vm.Family.HasLoaded);
        Assert.Single(vm.Family.Members);
        Assert.Equal("Mom A", vm.Family.Members[0].DisplayName);

        // Generate an active QR invite on Profile A
        vm.Family.NewMemberName = "Sister A";
        await vm.Family.CreateMemberAsync();
        Assert.True(vm.Family.HasActiveInvite);
        Assert.NotNull(vm.Family.ActiveQrCodeImage);

        // Start a slow in-flight load on Profile A that should be discarded on profile switch
        var staleLoadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStaleLoad = new TaskCompletionSource<FamilyMemberListResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        clientA.OnGetFamilyMembers = _ =>
        {
            staleLoadStarted.TrySetResult();
            return releaseStaleLoad.Task;
        };
        var staleLoadTask = vm.Family.LoadAsync();
        await staleLoadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Switch to Profile B -> immediately clears active invite, QR image, and Profile A members
        vm.SelectedProfile = vm.Profiles[1];

        Assert.False(vm.Family.HasActiveInvite);
        Assert.Null(vm.Family.ActiveQrCodeImage);
        Assert.Empty(vm.Family.Members);
        Assert.False(vm.Family.HasLoaded);
        Assert.Equal("https://pc-b.local:42833/app", vm.Family.PhonePortalUrl);

        // Connect Profile B -> auto-loads Tab 4 for Profile B
        await vm.RefreshStatusAsync();
        await profileBFamilyLoaded.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Complete Profile A's stale load -> MUST NOT overwrite Profile B!
        releaseStaleLoad.SetResult(new FamilyMemberListResponse(
            [new FamilyMemberDto("stale-a", "Stale Ghost", FamilyRoles.Locker, BaseNow, null, false, null)],
            true, 42833, "192.168.1.10"));
        await staleLoadTask;

        Assert.True(vm.Family.HasLoaded);
        Assert.Single(vm.Family.Members);
        Assert.Equal("Dad B", vm.Family.Members[0].DisplayName);
        Assert.Equal("https://pc-b.local:42899/app", vm.Family.PhonePortalUrl);
        Assert.False(vm.Family.HasActiveInvite);

        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task FamilyCommands_Api400PreservesConnectionAndUnexpectedErrorsSurfaceSafely()
    {
        var (vm, client, _, _, _) = CreateSut();
        await vm.RefreshStatusAsync();

        client.OnCreateFamilyMember = (_, _, _) =>
            throw new FocusLockApiException(ApiFailureKind.Api, "Duplicate family member name.", HttpStatusCode.Conflict);

        vm.Family.NewMemberName = "Mom";
        await vm.Family.CreateMemberAsync();

        Assert.True(vm.IsConnected);
        Assert.Equal("UNLOCKED", vm.StateText);
        Assert.True(vm.Family.IsStatusError);
        Assert.Equal("Duplicate family member name.", vm.Family.ErrorMessage);
        Assert.Equal("Duplicate family member name.", vm.BannerMessage);

        // Unexpected non-API error via AsyncRelayCommand is captured cleanly into ErrorMessage
        client.OnGetFamilyMembers = _ => throw new InvalidOperationException("Family boom");
        await vm.Family.RefreshCommand.ExecuteAsync();
        Assert.True(vm.Family.IsStatusError);
        Assert.Contains("Family boom", vm.Family.ErrorMessage);
    }

    [Fact]
    public async Task RefreshNowCommand_OnTab4_RefreshesFamilyMembersAndFormatsRelativeLastSeenAndIpv6Host()
    {
        var (vm, client, _, _, _) = CreateSut();
        var loadCount = 0;
        client.OnGetFamilyMembers = _ =>
        {
            Interlocked.Increment(ref loadCount);
            return Task.FromResult(new FamilyMemberListResponse(
                Members:
                [
                    new FamilyMemberDto("m1", "JustNow", FamilyRoles.Admin, BaseNow, BaseNow.AddSeconds(-20), false, null),
                    new FamilyMemberDto("m2", "HoursAgo", FamilyRoles.Parent, BaseNow.AddHours(-1), BaseNow.AddHours(-3), false, null),
                    new FamilyMemberDto("m3", "DaysAgo", FamilyRoles.Locker, BaseNow.AddDays(-2), BaseNow.AddDays(-2), false, null)
                ],
                FamilyPortalEnabled: true,
                FamilyHttpsPort: 42833,
                SuggestedHost: "fe80::1"));
        };

        await vm.RefreshStatusAsync();
        vm.SelectedTabIndex = 4;
        await vm.RefreshNowCommand.ExecuteAsync();

        Assert.True(Volatile.Read(ref loadCount) >= 1);
        Assert.Equal("https://[fe80::1]:42833/app", vm.Family.PhonePortalUrl);
        Assert.Equal("https://[fe80::1]:42833/app?pair=FL-TEST-1234", vm.Family.BuildPairingUrl("/app?pair=FL-TEST-1234"));

        var byName = vm.Family.Members.ToDictionary(m => m.DisplayName, m => m.LastSeenDisplay);
        Assert.Equal("Just now", byName["JustNow"]);
        Assert.Equal("3h ago", byName["HoursAgo"]);
        Assert.Equal("2d ago", byName["DaysAgo"]);
    }

    [Fact]
    public async Task ReissueInviteCommand_DisabledForRevokedMemberAndEnabledForActiveMember()
    {
        var (vm, client, _, _, _) = CreateSut();
        var activeMember = new FamilyMemberDto("m-active", "Mom", FamilyRoles.Parent, BaseNow.AddHours(-1), null, Revoked: false, RevokedUtc: null);
        var revokedMember = new FamilyMemberDto("m-revoked", "Old Phone", FamilyRoles.Locker, BaseNow.AddDays(-2), null, Revoked: true, RevokedUtc: BaseNow.AddDays(-1));
        client.OnGetFamilyMembers = _ => Task.FromResult(new FamilyMemberListResponse(
            [activeMember, revokedMember],
            FamilyPortalEnabled: true,
            FamilyHttpsPort: 42833,
            SuggestedHost: "192.168.1.42"));

        await vm.Family.LoadAsync();

        var activeRow = Assert.Single(vm.Family.Members, m => m.Id == "m-active");
        var revokedRow = Assert.Single(vm.Family.Members, m => m.Id == "m-revoked");

        Assert.True(vm.Family.ReissueInviteCommand.CanExecute(activeRow));
        Assert.False(vm.Family.ReissueInviteCommand.CanExecute(revokedRow));

        // Calling ReissueInviteAsync directly for a revoked member is a safe no-op
        await vm.Family.ReissueInviteAsync(revokedRow);
        Assert.Empty(client.ReissuedFamilyMemberIds);
        Assert.False(vm.Family.HasActiveInvite);
    }

    [Fact]
    public async Task CreateMemberAsync_RejectsDisplayNamesOver32Chars_AndAccepts32Chars()
    {
        var (vm, client, _, _, _) = CreateSut();
        Assert.Equal(32, FamilyViewModel.MaxDisplayNameLength);

        vm.Family.NewMemberName = new string('A', 33);
        await vm.Family.CreateMemberAsync();

        Assert.Empty(client.CreatedFamilyMembers);
        Assert.True(vm.Family.IsStatusError);
        Assert.Contains("32", vm.Family.StatusMessage);
        Assert.False(vm.Family.HasActiveInvite);

        var maxName = new string('B', 32);
        client.OnCreateFamilyMember = (name, role, _) => Task.FromResult(new FamilyInviteResponse(
            new FamilyMemberDto("m-max", name, role, BaseNow, null, false, null),
            PairingCode: "FL-32CH-AROK",
            ExpiresUtc: BaseNow.AddMinutes(5),
            PairPath: "/app?pair=FL-32CH-AROK"));

        vm.Family.NewMemberName = maxName;
        await vm.Family.CreateMemberAsync();

        Assert.Single(client.CreatedFamilyMembers);
        Assert.Equal(maxName, client.CreatedFamilyMembers[0].DisplayName);
        Assert.False(vm.Family.IsStatusError);
        Assert.True(vm.Family.HasActiveInvite);
    }
}
