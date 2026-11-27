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
}
