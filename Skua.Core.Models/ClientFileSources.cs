using System.Reflection;

namespace Skua.Core.Models;

public static class ClientFileSources
{
    public static string AssemblyVersion { get; } = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0.0";

    private static readonly string? _portableRoot = ResolvePortableRoot();

    /// <summary>
    /// True when the app is running from a portable layout (a "portable.txt"
    /// marker next to the executable, or SKUA_PORTABLE_DIR set).
    /// </summary>
    public static bool IsPortable { get; } = _portableRoot is not null;

    public static string SkuaDIR { get; } = _portableRoot
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Skua");

    public static string SkuaSettingsDIR { get; } = Path.Combine(SkuaDIR, "Skua.settings.json");
    public static string SkuaScriptsDIR { get; } = Path.Combine(SkuaDIR, "Scripts");
    public static string SkuaThemesDIR { get; } = Path.Combine(SkuaDIR, "themes");
    public static string SkuaOptionsDIR { get; } = Path.Combine(SkuaDIR, "options");
    public static string SkuaPluginsDIR { get; } = Path.Combine(SkuaDIR, "plugins");
    public static string SkuaAdvancedSkillsFile { get; } = Path.Combine(SkuaDIR, "AdvancedSkills.json");
    public static string SkuaQuestsFile { get; } = Path.Combine(SkuaDIR, "QuestData.json");
    public static string SkuaScriptsCommitFile { get; } = Path.Combine(SkuaDIR, "scripts-commit.txt");
    public static string SkuaJunkItemsFile { get; } = Path.Combine(SkuaScriptsDIR, "JunkItems.json");

    private static string? ResolvePortableRoot()
    {
        string? overrideDir = Environment.GetEnvironmentVariable("SKUA_PORTABLE_DIR");
        if (!string.IsNullOrWhiteSpace(overrideDir))
            return Path.GetFullPath(overrideDir);

        string marker = Path.Combine(AppContext.BaseDirectory, "portable.txt");
        if (File.Exists(marker))
            return Path.Combine(AppContext.BaseDirectory, "Data");

        return null;
    }
}
