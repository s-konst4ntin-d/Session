namespace Session.Client.Core.Protocol;

/// <summary>Нарушение спецификации протокола во входящих данных (структура, типы, null, неизвестные поля).</summary>
public sealed class ProtocolException : Exception
{
    public ProtocolException(string message) : base(message) { }

    public ProtocolException(string message, Exception inner) : base(message, inner) { }
}
