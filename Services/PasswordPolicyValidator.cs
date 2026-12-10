using System.Reflection;

namespace SRAAS.Api.Services;

public static class PasswordPolicyValidator
{
    public const int MinimumLength = 12;

    private static readonly Lazy<HashSet<string>> CommonPasswords = new(LoadCommonPasswords);

    public static (bool IsValid, string? ErrorMessage) Validate(string? password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinimumLength)
            return (false, $"Password must be at least {MinimumLength} characters long.");

        if (password.Length > 128)
            return (false, "Password cannot exceed 128 characters.");

        int categories = 0;
        if (password.Any(char.IsUpper)) categories++;
        if (password.Any(char.IsLower)) categories++;
        if (password.Any(char.IsDigit)) categories++;
        if (password.Any(c => !char.IsLetterOrDigit(c))) categories++;

        if (categories < 3)
            return (false, "Password must include at least 3 of: uppercase, lowercase, number, symbol.");

        if (CommonPasswords.Value.Contains(password.Trim()))
            return (false, "This password is too common. Please choose a stronger unique password.");

        return (true, null);
    }

    private static HashSet<string> LoadCommonPasswords()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var asm = Assembly.GetExecutingAssembly();
        var resName = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("common-passwords-10k.txt", StringComparison.OrdinalIgnoreCase));

        if (resName == null)
            return set;

        using var stream = asm.GetManifestResourceStream(resName);
        if (stream == null) return set;

        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            var trimmed = line.Trim();
            if (!string.IsNullOrEmpty(trimmed))
                set.Add(trimmed);
        }
        return set;
    }
}
