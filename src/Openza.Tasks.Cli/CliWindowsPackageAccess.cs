using Openza.Tasks.Application.Continuity;
using Openza.Tasks.Application.Runtime;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Credentials;

namespace Openza.Tasks.Cli;

internal interface ICliWindowsPackagePlatform
{
    WindowsPackagePlatformContext? GetCurrentPackage();
    ICredentialStore CreateReadOnlyCredentialStore(string resource);
}

internal sealed class CliWindowsPackageAccess(ICliWindowsPackagePlatform? platform)
{
    public async Task<OpenzaRuntimeContext> ResolveRuntimeAsync(
        OpenzaChannel channel, string? devOverride, CancellationToken cancellationToken = default)
    {
        var package = platform?.GetCurrentPackage();
        if (package is null) return OpenzaRuntimeContext.Create(channel, devOverride);
        var data = package.Resolve(channel);
        if (!await WindowsPackageContinuityReadiness.IsReadyAsync(data, package.FamilyName, cancellationToken).ConfigureAwait(false))
            throw new OperationRestrictedException("Open Openza Tasks Desktop once to complete Windows package setup before using the packaged CLI.");
        return data.Runtime;
    }

    public ICredentialStore CreateCredentialStore(
        OpenzaRuntimeContext runtime, Func<OpenzaRuntimeContext, ICredentialStore> fallback)
    {
        var package = platform?.GetCurrentPackage();
        if (package is null) return fallback(runtime);
        var packageRuntime = package.Resolve(runtime.Channel).Runtime;
        if (!string.Equals(packageRuntime.DataDirectory, runtime.DataDirectory, StringComparison.OrdinalIgnoreCase))
            throw new WindowsPackageContextException("The CLI runtime does not match the active package LocalFolder.");
        return platform!.CreateReadOnlyCredentialStore(package.CredentialResource(runtime.Channel));
    }

    public static CliWindowsPackageAccess CreateDefault()
    {
#if OPENZA_WINDOWS_CONTINUITY
        return new(new NativeCliWindowsPackagePlatform());
#else
        return new(null);
#endif
    }
}

#if OPENZA_WINDOWS_CONTINUITY
internal sealed class NativeCliWindowsPackagePlatform : ICliWindowsPackagePlatform
{
    public WindowsPackagePlatformContext? GetCurrentPackage()
    {
        if (!IsPackaged()) return null;
        WinRT.ComWrappersSupport.InitializeComWrappers();
        var id = Windows.ApplicationModel.Package.Current.Id;
        return new(id.Name, id.Publisher, id.FamilyName, Windows.Storage.ApplicationData.Current.LocalFolder.Path);
    }

    public ICredentialStore CreateReadOnlyCredentialStore(string resource) => new PackageVaultReader(resource);

    private static bool IsPackaged()
    {
        uint length = 0;
        var result = GetCurrentPackageFullName(ref length, null);
        if (result == 15700) return false;
        if (result is not (0 or 122)) throw new System.ComponentModel.Win32Exception(result);
        return true;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength,
        [System.Runtime.InteropServices.Out, System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)]
        System.Text.StringBuilder? packageFullName);

    private sealed class PackageVaultReader(string resource) : ICredentialStore
    {
        private readonly Lazy<Windows.Security.Credentials.PasswordVault> _vault = new(() => new());

        public Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var credential = _vault.Value.Retrieve(resource, key);
                credential.RetrievePassword();
                return Task.FromResult<string?>(credential.Password);
            }
            catch (System.Runtime.InteropServices.COMException exception) when (exception.HResult == unchecked((int)0x80070490))
            {
                return Task.FromResult<string?>(null);
            }
        }

        public Task SaveAsync(string key, string value, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The CLI package credential reader is read-only.");

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The CLI package credential reader is read-only.");
    }
}
#endif
