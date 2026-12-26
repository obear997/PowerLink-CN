using PowerLink.Core.State;

namespace PowerLink.Core.Tests;

public class AppDataPathsTests
{
    [Fact]
    public void DefaultStateFiles_AreOutsideVelopackInstallDirectory()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var installRoot = Path.Combine(local, "PowerLink-CN");

        Assert.Equal(Path.Combine(local, "PowerLink-CN-Data", "history.jsonl"), OperationHistoryStore.DefaultHistoryFilePath);
        Assert.Equal(Path.Combine(local, "PowerLink-CN-Data", "picked.json"), PickedSourceStore.DefaultStateFilePath);

        Assert.False(OperationHistoryStore.DefaultHistoryFilePath.StartsWith(installRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        Assert.False(PickedSourceStore.DefaultStateFilePath.StartsWith(installRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }
}
