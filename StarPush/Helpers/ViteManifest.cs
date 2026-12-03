namespace StarPush.Helpers;

public class ViteManifest {
    private static readonly Dictionary<string, Dictionary<string, ViteManifestEntry>> _manifests = new();
    private static readonly object Lock = new();

    public static ViteManifestEntry? GetEntry(string manifestPath, string entryKey = "dist") {
        if (!_manifests.TryGetValue(entryKey, out var manifest)) {
            lock (Lock) {
                if (!_manifests.TryGetValue(entryKey, out manifest)) {
                    manifest = LoadManifest(entryKey);
                    _manifests[entryKey] = manifest;
                }
            }
        }

        manifest.TryGetValue(manifestPath, out var entry);
        return entry;
    }

    private static Dictionary<string, ViteManifestEntry> LoadManifest(string distDir = "dist") {
        var manifestPath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", distDir, ".vite", "manifest.json");
        if (!File.Exists(manifestPath)) {
            return new Dictionary<string, ViteManifestEntry>();
        }

        var json = File.ReadAllText(manifestPath);
        return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, ViteManifestEntry>>(json)
               ?? new Dictionary<string, ViteManifestEntry>();
    }
}
