using Shared.Data.Models;

namespace Shared.Services.Privacy;

/// <summary>
/// Computes <see cref="PrivacyRequest.SubjectHash"/> when a request is created. Naming the person by email, by user ID
/// or by a participant ID equal to their email gives the same hash, so their requests can be found together.
/// </summary>
public interface IPrivacySubjectHasher
{
    /// <exception cref="ArgumentException">The input is blank.</exception>
    Task<string> HashAsync(PrivacySubjectInput input, CancellationToken cancellationToken);
}

public sealed class PrivacySubjectHasher : IPrivacySubjectHasher
{
    private readonly IPrivacySubjectResolver _resolver;
    private readonly IPseudonymiser _pseudonymiser;

    public PrivacySubjectHasher(IPrivacySubjectResolver resolver, IPseudonymiser pseudonymiser)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _pseudonymiser = pseudonymiser ?? throw new ArgumentNullException(nameof(pseudonymiser));
    }

    public async Task<string> HashAsync(PrivacySubjectInput input, CancellationToken cancellationToken)
    {
        var key = await _resolver.ResolveKeyAsync(input, cancellationToken);
        return _pseudonymiser.Pseudonymise(key);
    }
}
