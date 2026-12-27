using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace VmPortal.Core;

/// <summary>Secrets are encrypted with ASP.NET Data Protection; on Windows the key ring itself is protected with machine DPAPI.</summary>
public static class Secrets
{
    public static readonly string[] Known = ["Proxmox:Password", "Entra:ClientSecret"];

    public static string DataPath =>
        Environment.GetEnvironmentVariable("VMPORTAL_DATA")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VmPortal");

    public static void Configure(IDataProtectionBuilder b)
    {
        b.SetApplicationName("VmPortal");
        if (OperatingSystem.IsWindows()) b.ProtectKeysWithDpapi(protectToLocalMachine: true);
    }

    static string FilePath => Path.Combine(DataPath, "secrets.json");

    static IDataProtector Protector() =>
        DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(DataPath, "keys")), Configure).CreateProtector("VmPortal.Secrets.v1");

    public static Dictionary<string, string?> Load()
    {
        if (!File.Exists(FilePath)) return [];
        var protector = Protector();
        return Read().ToDictionary(kv => kv.Key, kv => (string?)protector.Unprotect(kv.Value));
    }

    static Dictionary<string, string> Read() =>
        File.Exists(FilePath) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath)) ?? [] : [];

    /// <summary>dotnet VmPortal.dll set-secret Proxmox:Password</summary>
    public static int SetFromConsole(string[] args)
    {
        var name = args.Length > 1 ? Known.FirstOrDefault(k => k.Equals(args[1], StringComparison.OrdinalIgnoreCase)) : null;
        if (name is null)
        {
            Console.Error.WriteLine("Gebruik: dotnet VmPortal.dll set-secret <" + string.Join(" | ", Known) + ">");
            return 1;
        }
        Console.Write($"Waarde voor {name} (wordt niet getoond): ");
        var value = Console.IsInputRedirected ? Console.ReadLine() ?? "" : ReadHidden();
        Console.WriteLine();
        if (value.Length == 0) { Console.Error.WriteLine("Leeg; niets opgeslagen."); return 1; }
        Directory.CreateDirectory(DataPath);
        var all = Read();
        all[name] = Protector().Protect(value);
        AtomicFile.Write(FilePath, JsonSerializer.Serialize(all, JsonDefaults.Indented));
        Console.WriteLine("Versleuteld opgeslagen. Herstart de app pool om de waarde te gebruiken.");
        return 0;
    }

    static string ReadHidden()
    {
        var sb = new System.Text.StringBuilder();
        while (Console.ReadKey(intercept: true) is { Key: not ConsoleKey.Enter } key)
        {
            if (key.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; }
            else if (!char.IsControl(key.KeyChar)) sb.Append(key.KeyChar);
        }
        return sb.ToString();
    }
}

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public static readonly JsonSerializerOptions Line = new(JsonSerializerDefaults.Web)
    { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
}

public static class AtomicFile
{
    public static void Write(string path, string content)
    {
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var w = new StreamWriter(fs)) { w.Write(content); w.Flush(); fs.Flush(flushToDisk: true); }
        if (File.Exists(path)) File.Replace(tmp, path, path + ".bak"); else File.Move(tmp, path);
    }
}
