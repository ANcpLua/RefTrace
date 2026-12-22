namespace RefTrace.EffectsFixture;

// Two files of one name, each with a file-local type of one name: compiled, only the hash of the path tells them apart.
file static class Local
{
    [Effects("filesystem")] public static void Clean(string path) => File.Delete(path);
}

public static class Second
{
    [Effects("filesystem")] public static void Clean(string path) => Local.Clean(path);
}
