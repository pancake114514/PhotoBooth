using System.Text.Json;
using System.Text.Json.Serialization;
using PhotoBooth.Core.Services;

namespace PhotoBooth.App;

public sealed class NativeUiState
{
    [JsonPropertyName("width")]
    public double Width { get; set; } = 1280;

    [JsonPropertyName("height")]
    public double Height { get; set; } = 800;

    [JsonPropertyName("isMaximized")]
    public bool IsMaximized { get; set; }

    [JsonPropertyName("sidebarCollapsed")]
    public bool SidebarCollapsed { get; set; }

    [JsonPropertyName("sidebarWidth")]
    public double SidebarWidth { get; set; } = 220;

    [JsonPropertyName("cell")]
    public int Cell { get; set; } = GridGeometry.CellDefault;
}

public static class NativeUiStateStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static NativeUiState Load(string userDataDir)
    {
        var path = Path.Combine(userDataDir, "native-ui-state.json");
        try
        {
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<NativeUiState>(File.ReadAllText(path));
                if (loaded is not null)
                {
                    loaded.Width = Math.Clamp(loaded.Width, 960, 7680);
                    loaded.Height = Math.Clamp(loaded.Height, 480, 4320);
                    loaded.SidebarWidth = Math.Clamp(loaded.SidebarWidth, 200, 400);
                    loaded.Cell = GridGeometry.ClampCell(loaded.Cell);
                    return loaded;
                }
            }
        }
        catch { }
        return new NativeUiState();
    }

    public static void Save(string userDataDir, NativeUiState state)
    {
        try
        {
            var path = Path.Combine(userDataDir, "native-ui-state.json");
            File.WriteAllText(path, JsonSerializer.Serialize(state, JsonOpts));
        }
        catch { }
    }
}
