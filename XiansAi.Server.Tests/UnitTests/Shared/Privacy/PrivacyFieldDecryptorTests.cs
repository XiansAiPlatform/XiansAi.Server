using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Moq;
using Shared.Services;
using Shared.Services.Privacy;
using Xunit;

namespace Tests.UnitTests.Shared.Privacy;

public class PrivacyFieldDecryptorTests
{
    private readonly Mock<ISecureEncryptionService> _messages = new();
    private readonly Mock<ISecretsEncryptionService> _secrets = new();

    private PrivacyFieldDecryptor Decryptor(Dictionary<string, string?>? settings = null) => new(
        _messages.Object,
        _secrets.Object,
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings ?? new() { ["EncryptionKeys:UniqueSecrets:ConversationMessageKey"] = "message-key" })
            .Build());

    [Fact]
    public void Message_text_is_decrypted_with_the_message_key()
    {
        _messages.Setup(x => x.Decrypt("cipher", "message-key")).Returns("hello");

        Assert.Equal("hello", Decryptor().DecryptMessageText("cipher"));
    }

    [Fact]
    public void The_base_secret_is_used_when_no_message_key_is_set()
    {
        _messages.Setup(x => x.Decrypt("cipher", "base")).Returns("hello");

        Assert.Equal("hello", Decryptor(new() { ["EncryptionKeys:BaseSecret"] = "base" }).DecryptMessageText("cipher"));
    }

    [Fact]
    public void Text_that_is_not_encrypted_is_returned_unchanged()
    {
        _messages.Setup(x => x.Decrypt(It.IsAny<string>(), It.IsAny<string>())).Throws<FormatException>();
        Assert.Equal("plain text", Decryptor().DecryptMessageText("plain text"));

        _messages.Setup(x => x.Decrypt(It.IsAny<string>(), It.IsAny<string>())).Throws<AuthenticationTagMismatchException>();
        Assert.Equal("bGVnYWN5", Decryptor().DecryptMessageText("bGVnYWN5"));
    }

    [Fact]
    public void A_missing_key_is_reported_without_identifiers()
    {
        var error = Assert.Throws<PrivacyRequestException>(() => Decryptor(new()).DecryptMessageText("cipher"));

        Assert.Contains("not configured", error.Message);
    }

    [Fact]
    public void Webhook_headers_that_cannot_be_decrypted_return_null()
    {
        _secrets.Setup(x => x.Decrypt("ok")).Returns("[]");
        _secrets.Setup(x => x.Decrypt("bad")).Throws<CryptographicException>();

        Assert.Equal("[]", Decryptor().DecryptWebhookHeaders("ok"));
        Assert.Null(Decryptor().DecryptWebhookHeaders("bad"));
    }

    [Fact]
    public void Text_that_cannot_be_decrypted_is_returned_unchanged()
    {
        _messages.Setup(x => x.Decrypt(It.IsAny<string>(), It.IsAny<string>())).Throws<CryptographicException>();
        Assert.Equal("corrupt", Decryptor().DecryptMessageText("corrupt"));

        _messages.Setup(x => x.Decrypt(It.IsAny<string>(), It.IsAny<string>())).Throws<ArgumentException>();
        Assert.Equal("short", Decryptor().DecryptMessageText("short"));
    }

    // Uses the real SecureEncryptionService, which throws several exception types for bad input.
    [Theory]
    [InlineData("dGVzdA==")]                    // valid base64, shorter than nonce + tag (OverflowException)
    [InlineData("hello world")]                 // plain text, not base64 (FormatException)
    [InlineData("wrong-key")]                   // encrypted with another key (AuthenticationTagMismatchException)
    public void Message_text_the_real_service_cannot_decrypt_is_returned_unchanged(string input)
    {
        var service = new SecureEncryptionService(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SecureEncryptionService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["EncryptionKeys:BaseSecret"] = "base" }).Build());
        var text = input == "wrong-key" ? service.Encrypt("hello", "another-key") : input;
        var decryptor = new PrivacyFieldDecryptor(service, _secrets.Object, new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["EncryptionKeys:UniqueSecrets:ConversationMessageKey"] = "message-key" })
            .Build());

        Assert.Equal(text, decryptor.DecryptMessageText(text));
        Assert.Equal("hello", decryptor.DecryptMessageText(service.Encrypt("hello", "message-key")));
    }

    // SecretsEncryptionService wraps every failure in an InvalidOperationException; this uses the real service.
    [Theory]
    [InlineData("wrong-key")]
    [InlineData("truncated")]
    [InlineData("not-base64")]
    public void Webhook_headers_the_real_service_cannot_decrypt_return_null(string damage)
    {
        var writer = SecretsService(Key(1));
        var encrypted = writer.Encrypt("[{\"Name\":\"X-Test\",\"Value\":\"1\"}]")!;
        var (reader, input) = damage switch
        {
            "wrong-key" => (SecretsService(Key(2)), encrypted),
            "truncated" => (writer, encrypted[..12]),
            _ => (writer, "%%% not base64 %%%")
        };
        var decryptor = new PrivacyFieldDecryptor(_messages.Object, reader, new ConfigurationBuilder().Build());

        Assert.Null(decryptor.DecryptWebhookHeaders(input));
        Assert.NotNull(new PrivacyFieldDecryptor(_messages.Object, writer, new ConfigurationBuilder().Build())
            .DecryptWebhookHeaders(encrypted));
    }

    private static string Key(byte fill) => Convert.ToBase64String(Enumerable.Repeat(fill, 32).ToArray());

    private static SecretsEncryptionService SecretsService(string key) => new(
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["EncryptionKeys:UniqueSecrets:AppIntegrationSecretKey"] = key })
            .Build(),
        Microsoft.Extensions.Logging.Abstractions.NullLogger<SecretsEncryptionService>.Instance);
}
