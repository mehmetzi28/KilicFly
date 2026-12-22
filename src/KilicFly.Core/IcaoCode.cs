namespace KilicFly.Core;

public static class IcaoCode
{
    /// <summary>
    /// A typed airport code as the database has it. A Turkish keyboard turns i into a dotted capital I, and has a
    /// dotless small one: neither is the I in LIRF.
    /// </summary>
    public static string Clean(string typed) => typed.Trim().Replace('\u0130', 'I').Replace('\u0131', 'I').ToUpperInvariant();
}
