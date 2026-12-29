using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace LockService.Security;

[SupportedOSPlatform("windows")]
public static class NamedPipeAcl
{
    private static readonly SecurityIdentifier LocalSystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier BuiltinAdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    public static PipeSecurity CreateAdminOnlyPipeSecurity()
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        var seen = new HashSet<SecurityIdentifier>();
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User is not null && seen.Add(identity.User))
        {
            security.AddAccessRule(new PipeAccessRule(identity.User, PipeAccessRights.FullControl, AccessControlType.Allow));
        }

        if (seen.Add(LocalSystemSid))
        {
            security.AddAccessRule(new PipeAccessRule(LocalSystemSid, PipeAccessRights.FullControl, AccessControlType.Allow));
        }

        if (seen.Add(BuiltinAdministratorsSid))
        {
            security.AddAccessRule(new PipeAccessRule(BuiltinAdministratorsSid, PipeAccessRights.FullControl, AccessControlType.Allow));
        }

        return security;
    }

    public static void ConfigureNamedPipe(KestrelServerOptions options, ServiceSettings settings)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.NamedPipeEnabled) return;

        ServiceSettings.ValidateNamedPipeName(settings.NamedPipeName);
        options.ListenNamedPipe(settings.NamedPipeName);
    }

    public static void ConfigureNamedPipeTransport(WebApplicationBuilder builder, ServiceSettings settings)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.NamedPipeEnabled) return;

        ServiceSettings.ValidateNamedPipeName(settings.NamedPipeName);
        var pipeSecurity = CreateAdminOnlyPipeSecurity();

        builder.WebHost.UseNamedPipes(options =>
        {
            // Allow Administrators to connect when the service runs as LocalSystem, governed strictly by pipeSecurity.
            options.CurrentUserOnly = false;
            options.PipeSecurity = pipeSecurity;
            options.CreateNamedPipeServerStream = context =>
            {
                var effectiveOptions = (context.PipeOptions & ~PipeOptions.CurrentUserOnly) | PipeOptions.Asynchronous;
                return NamedPipeServerStreamAcl.Create(
                    pipeName: context.NamedPipeEndPoint.PipeName,
                    direction: PipeDirection.InOut,
                    maxNumberOfServerInstances: NamedPipeServerStream.MaxAllowedServerInstances,
                    transmissionMode: PipeTransmissionMode.Byte,
                    options: effectiveOptions,
                    inBufferSize: 0,
                    outBufferSize: 0,
                    pipeSecurity: pipeSecurity);
            };
        });
    }
}
