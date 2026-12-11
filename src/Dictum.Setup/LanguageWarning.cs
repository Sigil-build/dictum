namespace Dictum.Setup;

/// <summary>
/// What init and doctor say when a profile lists languages that its speech model cannot be told: the model detects the
/// language by itself, among all of its own, and the list never reaches it.
/// </summary>
public static class LanguageWarning
{
    /// <param name="model">The model's title.</param>
    /// <param name="profile">The profile's name, or its id when it has none.</param>
    /// <param name="languages">The profile's language setting, as the config spells it.</param>
    /// <param name="modelLanguages">The model's languages; <c>*</c> among them for every language.</param>
    public static string Text(string model, string profile, string languages, IReadOnlyList<string> modelLanguages)
    {
        ArgumentNullException.ThrowIfNull(modelLanguages);
        var picks = modelLanguages.Contains("*") ? "picks a language by itself" : $"picks one of its {modelLanguages.Count} languages by itself";
        return $"{model} can't be told the language. Profile {profile} lists {languages}. {model} ignores that list and {picks}, "
            + "so what you say can come out in a similar language. If the language matters, keep a Whisper model for this profile.";
    }
}
