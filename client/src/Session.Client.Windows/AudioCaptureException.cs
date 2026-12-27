namespace Session.Client.Windows;

/// <summary>Ошибка захвата звука с сообщением, которое можно показать пользователю.</summary>
public sealed class AudioCaptureException : Exception
{
    public AudioCaptureException(string message, Exception? inner = null) : base(message, inner)
    {
    }

    public static string DescribeHResult(int hr) => $"HRESULT 0x{hr:X8}";
}
