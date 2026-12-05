using System.IO;
using System.Reflection;
using System.Security;
using AeroUS.Core.Config;

namespace AeroUS.App.Configuration;

internal sealed record ProfileStartupResult(
    string? ProfileJson,
    string? NoticeTitle,
    IReadOnlyList<string> Messages,
    bool HasErrors)
{
    public bool IsValid => ProfileJson is not null && Messages.Count == 0;
}

/// <summary>
/// Loads and validates the user's profile without letting ordinary file or profile errors
/// prevent the WPF shell from starting.
/// </summary>
internal static class ProfileStartupService
{
    private const string ExampleProfileResourceName = "AeroUS.App.profile.example.json";

    public static ProfileStartupResult Initialize(string applicationDirectory)
    {
        string fullApplicationDirectory;
        try
        {
            fullApplicationDirectory = Path.GetFullPath(applicationDirectory);
        }
        catch (Exception exception) when (IsExpectedFileException(exception))
        {
            return CreateError(
                "PROFILE FOLDER UNAVAILABLE",
                "The AeroUS application folder could not be accessed.");
        }

        var profilePath = Path.Combine(fullApplicationDirectory, "profile.json");
        var exampleProfilePath = Path.Combine(fullApplicationDirectory, "profile.example.json");

        if (!File.Exists(profilePath))
        {
            try
            {
                EnsureExampleProfileExists(exampleProfilePath);
            }
            catch (Exception exception) when (IsExpectedFileException(exception))
            {
                return CreateError(
                    "PROFILE SETUP FAILED",
                    $"The example profile could not be prepared: {exception.Message}");
            }

            return new ProfileStartupResult(
                ProfileJson: null,
                NoticeTitle: "PROFILE SETUP REQUIRED",
                Messages:
                [
                    "No profile.json was found in the AeroUS application folder.",
                    "An example is available as profile.example.json. Copy it to profile.json, replace the placeholder server values, then restart AeroUS."
                ],
                HasErrors: false);
        }

        string profileJson;
        try
        {
            profileJson = File.ReadAllText(profilePath);
        }
        catch (Exception exception) when (IsExpectedFileException(exception))
        {
            return CreateError(
                "PROFILE COULD NOT BE READ",
                $"AeroUS could not read profile.json: {exception.Message}");
        }

        ProfileValidationResult validation;
        try
        {
            validation = new ProfileValidator().Validate(profileJson, fullApplicationDirectory);
        }
        catch (Exception exception) when (IsExpectedFileException(exception) || exception is InvalidOperationException)
        {
            return new ProfileStartupResult(
                ProfileJson: profileJson,
                NoticeTitle: "PROFILE COULD NOT BE VALIDATED",
                Messages: ["AeroUS could not validate profile.json. Check that the file and its paths are accessible."],
                HasErrors: true);
        }

        if (!validation.IsValid)
        {
            return new ProfileStartupResult(
                ProfileJson: profileJson,
                NoticeTitle: "PROFILE NEEDS ATTENTION",
                Messages: validation.Errors,
                HasErrors: true);
        }

        return new ProfileStartupResult(
            ProfileJson: profileJson,
            NoticeTitle: null,
            Messages: Array.Empty<string>(),
            HasErrors: false);
    }

    private static void EnsureExampleProfileExists(string exampleProfilePath)
    {
        if (File.Exists(exampleProfilePath))
        {
            return;
        }

        using var source = typeof(ProfileStartupService).Assembly
            .GetManifestResourceStream(ExampleProfileResourceName)
            ?? throw new FileNotFoundException("The bundled example profile is unavailable.");

        try
        {
            using var destination = new FileStream(
                exampleProfilePath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Read);
            source.CopyTo(destination);
        }
        catch (IOException) when (File.Exists(exampleProfilePath))
        {
            // Another startup path created the example file first. Never overwrite it.
        }
    }

    private static ProfileStartupResult CreateError(string title, string message) =>
        new(
            ProfileJson: null,
            NoticeTitle: title,
            Messages: [message],
            HasErrors: true);

    private static bool IsExpectedFileException(Exception exception) => exception is
        ArgumentException or IOException or NotSupportedException or SecurityException or UnauthorizedAccessException;
}
