namespace Openza.Tasks.Core.Services;

public enum RestoreStage
{
    Downloading,
    Verifying,
    CreatingSafetyPoint,
    Replacing,
}
