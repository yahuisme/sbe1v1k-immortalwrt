using System.IO;

namespace Assistant;

// Retain the original diagnostic and its translation together. Never parse or
// translate names, paths, system errors or device responses as UI strings.
internal sealed record UiText(string Zh, string En)
{
    public bool ShowAddress { get; init; }
    public string Get(bool english) => english ? En : Zh;
    public static implicit operator UiText(string literal) => new(literal, literal);
    public static UiText operator +(UiText a, UiText b) => new(a.Zh + b.Zh, a.En + b.En);
    public static UiText operator +(UiText a, string b) => new(a.Zh + b, a.En + b);
    public static UiText operator +(string a, UiText b) => new(a + b.Zh, a + b.En);

    public static UiText Error(Exception ex) => ex is UiException known ? known.Text :
        ex.Data[typeof(UiText)] as UiText ?? new(ex.Message, ex.Message);

    // Preserve exception types and inner exceptions for recovery and retry logic.
    public T Attach<T>(T error) where T : Exception
    {
        error.Data[typeof(UiText)] = this;
        return error;
    }

    public InvalidDataException Invalid() => Attach(new InvalidDataException(Zh));
    public IOException Io(Exception? cause = null) => Attach(new IOException(Zh, cause));
}

internal class UiException(UiText text, Exception? cause = null) : Exception(text.Zh, cause)
{
    public UiText Text { get; } = text;
}
