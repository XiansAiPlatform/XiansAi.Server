using System.Security.Cryptography;

namespace Shared.Services.Privacy;

/// <summary>Decrypts stored fields so an export shows the person readable data.</summary>
public interface IPrivacyFieldDecryptor
{
    /// <summary>Decrypts conversation message text. Text that isn't encrypted is returned unchanged.</summary>
    string DecryptMessageText(string text);

    /// <summary>Decrypts a webhook call's headers (a JSON list). Null if they can't be decrypted.</summary>
    string? DecryptWebhookHeaders(string encryptedHeaders);
}

internal sealed class PrivacyFieldDecryptor : IPrivacyFieldDecryptor
{
    private readonly ISecureEncryptionService _messageEncryption;
    private readonly ISecretsEncryptionService _secretsEncryption;
    private readonly IConfiguration _configuration;

    public PrivacyFieldDecryptor(
        ISecureEncryptionService messageEncryption, ISecretsEncryptionService secretsEncryption, IConfiguration configuration)
    {
        _messageEncryption = messageEncryption ?? throw new ArgumentNullException(nameof(messageEncryption));
        _secretsEncryption = secretsEncryption ?? throw new ArgumentNullException(nameof(secretsEncryption));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    }

    // Same rules as ConversationRepository: any text that can't be decrypted is left as it is. SecureEncryptionService
    // throws several types for bad input (for example OverflowException for short payloads), so all are caught.
    // A missing key is checked first and still fails.
    public string DecryptMessageText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var secret = MessageSecret();
        try
        {
            return _messageEncryption.Decrypt(text, secret);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return text; // Not encrypted, legacy or truncated data.
        }
    }

    // SecretsEncryptionService wraps every decryption failure in an InvalidOperationException.
    public string? DecryptWebhookHeaders(string encryptedHeaders)
    {
        try
        {
            return _secretsEncryption.Decrypt(encryptedHeaders);
        }
        catch (Exception exception) when (
            exception is FormatException or CryptographicException or InvalidOperationException)
        {
            return null;
        }
    }

    // Same key ConversationRepository uses.
    private string MessageSecret()
    {
        var secret = _configuration["EncryptionKeys:UniqueSecrets:ConversationMessageKey"];
        if (!string.IsNullOrWhiteSpace(secret))
        {
            return secret;
        }

        secret = _configuration["EncryptionKeys:BaseSecret"];
        return string.IsNullOrWhiteSpace(secret)
            ? throw new PrivacyRequestException("The conversation message encryption key is not configured.")
            : secret;
    }
}
