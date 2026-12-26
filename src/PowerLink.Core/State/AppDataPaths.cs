namespace PowerLink.Core.State;

/// <summary>
/// 应用用户数据的路径。数据目录必须与 Velopack 安装根目录（%LocalAppData%\PowerLink-CN）分开：
/// 安装/更新会整体替换安装目录，放在其中的 history.jsonl / picked.json 会被清掉。
/// </summary>
public static class AppDataPaths
{
    public static string DataDirectory { get; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PowerLink-CN-Data");

    public static string HistoryFile => Path.Combine(DataDirectory, "history.jsonl");

    public static string PickedSourceFile => Path.Combine(DataDirectory, "picked.json");

    /// <summary>v0.2.4 及更早版本的旧数据目录（与 Velopack 安装根目录重合，不再用于写入）。</summary>
    public static string LegacyDataDirectory { get; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PowerLink-CN");

    /// <summary>
    /// 若旧目录下还留有状态文件且新目录中尚不存在，则复制到新数据目录。
    /// 只复制、不删除旧文件；任何 IO 失败都静默（不能因迁移失败影响启动）。
    /// </summary>
    public static void MigrateLegacyFileIfNeeded(string fileName)
    {
        try
        {
            var legacy = Path.Combine(LegacyDataDirectory, fileName);
            var target = Path.Combine(DataDirectory, fileName);
            if (File.Exists(target) || !File.Exists(legacy))
                return;

            Directory.CreateDirectory(DataDirectory);
            File.Copy(legacy, target, overwrite: false);
        }
        catch (IOException)
        {
            // 目标已存在（并发）或迁移失败：保留现状，不阻塞启动。
        }
        catch (UnauthorizedAccessException)
        {
            // 无权限读取旧文件：保留现状，不阻塞启动。
        }
    }
}
