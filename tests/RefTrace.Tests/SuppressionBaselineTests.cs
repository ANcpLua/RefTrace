using RefTrace.Build;

namespace RefTrace.Tests;

// What `ref suppressions` compares with the default branch, against a real Git repository and without a build.
[TestClass]
public sealed class SuppressionBaselineTests(TestContext context)
{
    private async Task Git(string root, params string[] arguments)
    {
        var result = await ProcessCapture.RunAsync("git", ["-c", "user.name=RefTrace", "-c", "user.email=reftrace@example.invalid", "-c", "commit.gpgsign=false", .. arguments],
            root, TimeSpan.FromMinutes(1), context.CancellationToken);
        Assert.AreEqual(0, result.ExitCode, result.Error);
    }

    [TestMethod]
    public async Task AFileWhoseNameAtTheMergeBaseIsTooLongToStat_KeepsItsSuppressions()
    {
        var root = PathSpelling.RealPath(Directory.CreateDirectory(Path.Combine(context.TestTempDirectory!, "baseline-" + Guid.NewGuid().ToString("N"))).FullName);
        // `<commit>:<folder>/Old.cs` names no file, but `git show` stats it as one: past 255 bytes in one part on Linux
        // and macOS, and past 260 characters of the whole path on Windows, Git dies with "Filename too long". The file
        // itself stays short enough for Git on Windows to add it.
        var length = OperatingSystem.IsWindows() ? 240 - root.Length - "/Old.cs".Length - 1 : 230;
        if (length < 1) Assert.Inconclusive($"The test folder {root} leaves no room for the folder name below Windows' 260 characters.");
        var folder = new string('f', length);
        Directory.CreateDirectory(Path.Combine(root, folder));
        var file = Path.Combine(root, folder, "Old.cs");
        await File.WriteAllTextAsync(file, "namespace Lib;\n\n#pragma warning disable CS0169\nclass Old { }\n", context.CancellationToken);
        await Git(root, "init", "-q", "-b", "main");
        await Git(root, "add", "-A");
        await Git(root, "commit", "-q", "--no-verify", "-m", "base");
        await Git(root, "checkout", "-q", "-b", "work");
        // The branch changes the file around the suppression, so the file is one to compare.
        await File.AppendAllTextAsync(file, "class Added { }\n", context.CancellationToken);
        var shown = $"{folder}/Old.cs";
        var current = SourceSuppressions.Read(shown, await File.ReadAllTextAsync(file, context.CancellationToken)).Suppressions;

        var compared = await SuppressionBaseline.CompareAsync(root, current,
            (executable, arguments, directory, timeout) => ProcessCapture.RunAsync(executable, arguments, directory, timeout, context.CancellationToken));

        Assert.IsNull(compared.Problem);
        Assert.AreEqual("main", compared.Base?.Ref);
        Assert.AreEqual(1, current.Count);
        Assert.IsEmpty(compared.New, string.Join(", ", compared.New.Select(item => $"{item.Key.Path}:{item.Key.Line} {item.Key.Id} {item.Value}")));
    }
}
