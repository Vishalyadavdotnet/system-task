using SRAAS.Api.Services;

namespace SRAAS.Tests.Unit;

public class PasswordPolicyValidatorTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Short1!")]
    [InlineData("Eleven1234!")]
    public void Validate_RejectsPasswordsUnderMinimumLength(string? password)
    {
        var (isValid, error) = PasswordPolicyValidator.Validate(password);
        Assert.False(isValid);
        Assert.Contains("12", error);
    }

    [Theory]
    [InlineData("onlylowercaseletters")]
    [InlineData("ONLYUPPERCASELETTERS")]
    [InlineData("123456789012345")]
    [InlineData("lowercase123456")]
    public void Validate_RejectsPasswordsMissingComplexity(string password)
    {
        var (isValid, _) = PasswordPolicyValidator.Validate(password);
        Assert.False(isValid);
    }

    [Theory]
    [InlineData("Mailcreated5240")]
    public void Validate_RejectsTop10kCommonPasswordsEvenWhenComplex(string commonPassword)
    {
        var (isValid, error) = PasswordPolicyValidator.Validate(commonPassword);
        Assert.False(isValid);
        Assert.Contains("too common", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_RejectsExcessivelyLongPassword()
    {
        var (isValid, _) = PasswordPolicyValidator.Validate(new string('A', 129) + "a1!");
        Assert.False(isValid);
    }

    [Theory]
    [InlineData("SraasSecure#2026!")]
    [InlineData("Correct-Horse-99")]
    public void Validate_AcceptsStrongUniquePasswords(string password)
    {
        var (isValid, error) = PasswordPolicyValidator.Validate(password);
        Assert.True(isValid, error);
        Assert.Null(error);
    }
}
