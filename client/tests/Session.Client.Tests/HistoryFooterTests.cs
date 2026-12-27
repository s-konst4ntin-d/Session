using Session.Client.Core.Assistant;

namespace Session.Client.Tests;

/// <summary>Задача 18: «Ответ скопирован» не перекрывает подтверждение «Очистить всю историю?».</summary>
public class HistoryFooterTests
{
    private const string Note = "История хранится только в памяти.";

    [Fact]
    public void Default_text_is_shown_until_a_note_or_a_confirmation()
    {
        var footer = new HistoryFooter(Note);

        Assert.Equal(Note, footer.Text);
        Assert.False(footer.Confirming);
    }

    [Fact]
    public void Note_replaces_the_default_text_and_goes_away_on_expire()
    {
        var footer = new HistoryFooter(Note);

        int version = footer.ShowNote("Ответ скопирован.")!.Value;
        Assert.Equal("Ответ скопирован.", footer.Text);

        footer.Expire(version);
        Assert.Equal(Note, footer.Text);
    }

    [Fact]
    public void Older_timer_does_not_remove_a_newer_note()
    {
        var footer = new HistoryFooter(Note);
        int first = footer.ShowNote("Ответ скопирован.")!.Value;
        int second = footer.ShowNote("Не удалось скопировать.")!.Value;

        footer.Expire(first);

        Assert.Equal("Не удалось скопировать.", footer.Text);
        footer.Expire(second);
        Assert.Equal(Note, footer.Text);
    }

    [Fact]
    public void Confirmation_displaces_a_note_and_the_note_timer_does_not_replace_it()
    {
        var footer = new HistoryFooter(Note);
        int version = footer.ShowNote("Ответ скопирован.")!.Value;

        footer.BeginConfirm();                       // нажали «Очистить», пока висит «Ответ скопирован»
        Assert.Equal(HistoryFooter.ConfirmText, footer.Text);

        footer.Expire(version);                      // таймер сообщения сработал позже
        Assert.Equal(HistoryFooter.ConfirmText, footer.Text);
        Assert.True(footer.Confirming);
    }

    [Fact]
    public void Copy_during_a_confirmation_does_not_cover_it()
    {
        var footer = new HistoryFooter(Note);
        footer.BeginConfirm();

        int? version = footer.ShowNote("Ответ скопирован.");

        Assert.Null(version);
        Assert.Equal(HistoryFooter.ConfirmText, footer.Text);
    }

    [Fact]
    public void After_the_confirmation_ends_the_default_text_returns_not_the_old_note()
    {
        var footer = new HistoryFooter(Note);
        int version = footer.ShowNote("Ответ скопирован.")!.Value;
        footer.BeginConfirm();

        footer.EndConfirm();

        Assert.Equal(Note, footer.Text);
        footer.Expire(version);
        Assert.Equal(Note, footer.Text);
    }

    [Fact]
    public void Note_can_be_shown_again_after_the_confirmation()
    {
        var footer = new HistoryFooter(Note);
        footer.BeginConfirm();
        footer.EndConfirm();

        int version = footer.ShowNote("Ответ скопирован.")!.Value;

        Assert.Equal("Ответ скопирован.", footer.Text);
        footer.Expire(version);
        Assert.Equal(Note, footer.Text);
    }
}
