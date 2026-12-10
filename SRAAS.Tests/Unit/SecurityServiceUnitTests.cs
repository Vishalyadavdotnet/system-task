using System.Security.Cryptography;
using System.Text;
using SRAAS.Api.Services;
using SRAAS.Tests.Infrastructure;

namespace SRAAS.Tests.Unit;

public class SecurityServiceUnitTests
{
    [Fact]
    public void PasswordService_HashesAndVerifiesWithArgon2()
    {
        var svc = new PasswordService();
        var hash = svc.Hash("UniqueStrongPass#2026");

        Assert.StartsWith("$argon2", hash);
        Assert.True(svc.Verify("UniqueStrongPass#2026", hash));
        Assert.False(svc.Verify("WrongPassword#2026", hash));
    }

    [Fact]
    public void Sha256FixedTimeEquals_MatchesCaseAndRejectsTamperedKey()
    {
        var key = "sraas_test_key_1234567890";
        var storedHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();

        var providedValid = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var providedInvalid = SHA256.HashData(Encoding.UTF8.GetBytes(key + "x"));
        var storedBytes = Convert.FromHexString(storedHex);

        Assert.True(CryptographicOperations.FixedTimeEquals(providedValid, storedBytes));
        Assert.False(CryptographicOperations.FixedTimeEquals(providedInvalid, storedBytes));
    }

    [Fact]
    public async Task FakeStorage_UploadSignAndDeleteCycleWorks()
    {
        var fake = new FakeSupabaseStorageService();
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes("test-bytes"));

        var (ok, err) = await fake.UploadAsync("org1/file.jpg", ms, "image/jpeg");
        Assert.True(ok);
        Assert.Null(err);

        var url = await fake.CreateSignedUrlAsync("org1/file.jpg");
        Assert.NotNull(url);

        Assert.True(await fake.DeleteBatchAsync(["org1/file.jpg"]));
        Assert.Null(await fake.CreateSignedUrlAsync("org1/file.jpg"));
    }

    [Fact]
    public void SerializableRetryHelper_DetectsNonSerializationAsFalse()
    {
        Assert.False(SerializableRetryHelper.IsSerializationFailure(new InvalidOperationException("nope")));
    }
}
