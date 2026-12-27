namespace Session.Client.Core.Voice;

/// <summary>
/// Синтез и воспроизведение речи (реализация — в Session.Client.Windows). Методы не блокируют вызывающего и не
/// вызывают <see cref="Finished"/> из самого себя синхронно: синтез и звук идут в фоне. Звук существует только в
/// памяти, на диск не пишется.
/// </summary>
public interface ISpeechPlayer
{
    /// <summary>Начинает озвучивание <paramref name="text"/>; предыдущее, если оно ещё идёт, прерывается.</summary>
    /// <param name="ticket">Номер озвучивания: по нему планировщик отличает завершение текущего от запоздавшего завершения прерванного.</param>
    void Start(long ticket, string text);

    /// <summary>Прерывает текущее озвучивание (если оно есть).</summary>
    void Cancel();

    /// <summary>
    /// Озвучивание <c>ticket</c> закончилось: дочитано, прервано или не удалось. Второй аргумент — понятный
    /// пользователю текст ошибки (без секретов); null — без ошибки. Вызывается из любого потока.
    /// </summary>
    event Action<long, string?>? Finished;
}
