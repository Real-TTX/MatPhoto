namespace MatPhoto.Services;

/// <summary>
/// The answer of a change in the business layer: what came out of it, or what is wrong (already worded for the person) and, where it is about one, the field of
/// the API for apps it is about (<see cref="Field"/>; the pages show the message at their own field).
/// </summary>
public sealed record Outcome<T>(T? Value, string? Error, bool NotAllowed = false, string? Field = null)
{
    public bool Ok => Error is null && !NotAllowed;

    public static Outcome<T> Success(T value) => new(value, null);

    public static Outcome<T> Fail(string error, string? field = null) => new(default, error, Field: field);

    /// <summary>The record does not exist or the person may not do this: the page answers 404, exactly like for a record that is not there.</summary>
    public static Outcome<T> Denied() => new(default, null, true);
}
