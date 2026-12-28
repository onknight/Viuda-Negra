namespace ViudaNegra;

/// <summary>
/// Moves a model that's in the wrong folder to the right one. If the right folder already has it, the extra copy is
/// set aside next to the models folder, where no program looks. Nothing is ever deleted or replaced.
/// </summary>
public static class Tidy
{
    /// <summary>A main model on its own belongs in the diffusion folder. Only copies in the checkpoint folder count as out of place.</summary>
    public static List<string> OutOfPlace(string models, List<string> copies, string place)
    {
        if (place != "diffusion") return [];
        var places = ModelFolders.Places(models).ToDictionary(p => p.Key, p => ModelFolders.RealPath(p.Path));
        // Forge keeps both kinds in one folder, so nothing is out of place there.
        if (places["diffusion"].Equals(places["checkpoint"], StringComparison.OrdinalIgnoreCase)) return [];
        string wrong = places["checkpoint"] + Path.DirectorySeparatorChar;
        return copies.Where(c => Path.Combine(ModelFolders.RealPath(Path.GetDirectoryName(c)!), Path.GetFileName(c)).StartsWith(wrong, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public static string Aside(string models) => Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(models)) ?? models, "Viuda Negra set aside");

    /// <summary>Does the moving and says what it did, one line for each file.</summary>
    public static List<string> Move(string models, List<string> copies, string place)
    {
        var wrong = OutOfPlace(models, copies, place);
        bool placed = copies.Count > wrong.Count;
        var said = new List<string>();
        foreach (string from in wrong)
        {
            string folder = placed ? Aside(models) : ModelFolders.Places(models).First(p => p.Key == place).Path;
            string name = Path.GetFileName(from), to = Path.Combine(folder, name);
            try
            {
                Directory.CreateDirectory(folder);
                for (int i = 2; placed && File.Exists(to); i++) to = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");
                File.Move(from, to); // refuses to replace an existing file
                foreach (var (old, moved) in Sidecar.Beside(from, to))
                    if (!File.Exists(moved)) File.Move(old, moved);
                said.Add(placed ? $"The extra copy of {name} was set aside in {folder}." : $"{name} was moved to {folder}.");
                placed = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new HubException($"Couldn't move {name}. If another program is using it, close that program and try again. {e.Message}");
            }
            finally { ModelFolders.ForgetShelf(); }
        }
        return said;
    }
}
