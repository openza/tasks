using Openza.Tasks.Application.Runtime;

namespace Openza.Tasks.Application.Continuity;

public sealed record WindowsPackagePlatformContext(
    string Name, string Publisher, string FamilyName, string LocalFolder)
{
    public WindowsPackageDataContext Resolve(OpenzaChannel channel)
    {
        ValidateIdentity(channel, Name, Publisher);
        if (!FamilyName.StartsWith(Name + "_", StringComparison.Ordinal) || FamilyName.Length <= Name.Length + 1)
            throw new WindowsPackageContextException("The package family does not match the continuity identity.");
        try { return WindowsPackageDataContext.FromLocalFolder(channel, Name, LocalFolder); }
        catch (ArgumentException exception) { throw new WindowsPackageContextException(exception.Message); }
    }

    public string CredentialResource(OpenzaChannel channel) =>
        $"Openza.Tasks.Desktop/{FamilyName}/{Resolve(channel).Runtime.CredentialNamespace}";

    public static void ValidateIdentity(OpenzaChannel channel, string name, string publisher)
    {
        var expected = channel switch
        {
            OpenzaChannel.Dev => ("Openza.OpenzaTasks.Dev", "CN=Openza"),
            OpenzaChannel.Production => ("Openza.OpenzaTasks", "CN=DAC3BFD1-0B27-4912-85AF-DB96E18108D1"),
            _ => throw new WindowsPackageContextException("Windows continuity supports only Dev and Production packages."),
        };
        if (name != expected.Item1 || publisher != expected.Item2)
            throw new WindowsPackageContextException("Windows continuity requires the matching package identity and publisher.");
    }
}

public sealed class WindowsPackageContextException(string message) : Exception(message);
