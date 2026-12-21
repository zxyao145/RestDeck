namespace RestDeck.Tests;

/// <summary>Builds fully qualified host paths for fake-runner fixtures without using live directories.</summary>
internal static class FixtureHostPath
{
    public static string FromRoot(string slashRootedPath) =>
        OperatingSystem.IsWindows() ? Path.GetPathRoot(Environment.SystemDirectory)![..2] + slashRootedPath : slashRootedPath;
}
