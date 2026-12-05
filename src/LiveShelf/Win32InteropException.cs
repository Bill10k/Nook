namespace LiveShelf;

internal sealed class Win32InteropException : Exception
{
    public Win32InteropException(string message, int nativeErrorCode = 0)
        : base(message)
    {
        NativeErrorCode = nativeErrorCode;
    }

    internal int NativeErrorCode { get; }
}
