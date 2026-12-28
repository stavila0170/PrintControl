using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Markup;

namespace PrintControl;

public static class UiText
{
    private static readonly Lazy<Dictionary<string, string>> English = new(() =>
    {
        using var resource = typeof(UiText).Assembly.GetManifestResourceStream("PrintControl.UiText.en.json")
            ?? throw new InvalidOperationException("The English language resource is missing.");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(resource)
            ?? throw new InvalidOperationException("The English language resource is empty.");
    });

    private static string PreferencesPath => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "PrintControl", "ui-language.txt");

    public static bool IsEnglish { get; private set; }

    internal static bool IsLanguageOverride(string argument) =>
        string.Equals(argument, "--english", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(argument, "--romanian", StringComparison.OrdinalIgnoreCase);

    internal static void LoadPreference(string[] args)
    {
        IsEnglish = false;
        if (args.Contains("--english", StringComparer.OrdinalIgnoreCase))
        {
            IsEnglish = true;
            return;
        }
        if (args.Contains("--romanian", StringComparer.OrdinalIgnoreCase)) return;
        try
        {
            if (File.Exists(PreferencesPath))
                IsEnglish = string.Equals(File.ReadAllText(PreferencesPath).Trim(), "en", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            IsEnglish = false;
        }
    }

    internal static void SavePreference(bool english)
    {
        var path = PreferencesPath;
        var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, $"ui-language-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, english ? "en" : "ro");
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public static string Get(string text) => Get(text, IsEnglish);

    internal static string Get(string text, bool english)
    {
        if (!english) return text;
        if (English.Value.TryGetValue(text, out var translation)) return translation;

        var diagnosticStart = text.LastIndexOf(" [PC-", StringComparison.Ordinal);
        if (diagnosticStart > 0 && text.EndsWith(']') &&
            English.Value.TryGetValue(text[..diagnosticStart], out translation))
            return translation + text[diagnosticStart..];

        return text;
    }

    public static string Format(FormattableString text) => IsEnglish
        ? string.Format(CultureInfo.CurrentCulture, Get(text.Format), text.GetArguments())
        : text.ToString(CultureInfo.CurrentCulture);
}

[MarkupExtensionReturnType(typeof(string))]
public sealed class UiLabelExtension : MarkupExtension
{
    public string Source { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider) => UiText.Get(Source);
}
