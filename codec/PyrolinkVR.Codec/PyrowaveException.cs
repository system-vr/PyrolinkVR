namespace PyrolinkVR.Codec;

/// <summary>Thrown when a native codec call returns a non-success result.</summary>
public sealed class PyrowaveException : Exception
{
    public PyrowaveException(PyrowaveResult result, string operation)
        : base($"{operation} failed: {result}")
    {
        Result = result;
        Operation = operation;
    }

    public PyrowaveResult Result { get; }

    public string Operation { get; }
}

internal static class NativeCheck
{
    internal static void ThrowIfFailed(int result, string operation)
    {
        if (result != (int)PyrowaveResult.Success)
            throw new PyrowaveException((PyrowaveResult)result, operation);
    }
}