namespace AeroUS.Core.Config;

/// <summary>
/// The outcome of validating a sing-box profile for AeroUS.
/// </summary>
public sealed class ProfileValidationResult
{
    internal ProfileValidationResult(IEnumerable<string> errors)
    {
        Errors = Array.AsReadOnly(errors.ToArray());
    }

    public IReadOnlyList<string> Errors { get; }

    public bool IsValid => Errors.Count == 0;
}
