using Session.Client.Core.Assistant;

namespace Session.Client.Tests;

/// <summary>Задача 18: кнопка «По содержимому» снимает ручную высоту окна, и это переживает перезапуск.</summary>
public class AutoHeightSettingsTests
{
    [Fact]
    public void Resetting_the_manual_height_is_saved_and_the_next_start_is_auto_height()
    {
        string path = Path.Combine(Path.GetTempPath(), $"session-settings-{Guid.NewGuid():N}.json");
        try
        {
            var store = new JsonSettingsStore(path);
            store.Save(new AppSettings { PanelLeft = 10, PanelTop = 20, PanelWidth = 480, PanelHeight = 640 });
            Assert.Equal(640, store.Load().PanelHeight);

            // То, что делает окно по кнопке: высота по содержимому — поле пустое, остальное не меняется.
            store.Save(store.Load() with { PanelHeight = null });

            var loaded = new JsonSettingsStore(path).Load();
            Assert.Null(loaded.PanelHeight);
            Assert.Equal(480, loaded.PanelWidth);
            Assert.Equal(10, loaded.PanelLeft);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
