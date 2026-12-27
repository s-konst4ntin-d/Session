using Session.Client.Core.Assistant;

namespace Session.Client.Tests;

/// <summary>Задача 10b: переключатели ответов применяются в момент клика (файл настроек и сессия), без «Сохранить».</summary>
public class OutputsApplierTests
{
    private sealed class FakeTarget : IOutputsTarget
    {
        public List<string> Log { get; } = [];
        public List<OutputSettings> Sent { get; } = [];
        public TimeSpan Delay { get; set; }
        public Exception? Failure { get; set; }

        public async Task SetOutputsAsync(OutputSettings outputs)
        {
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay);
            Log.Add("send");
            Sent.Add(outputs);
            if (Failure is not null) throw Failure;
        }
    }

    private sealed class Rig
    {
        public Rig(OutputSettings? initial = null)
        {
            Stored = initial ?? OutputSettings.Default;
            Applier = new OutputsApplier(
                () => Stored,
                outputs =>
                {
                    Target.Log.Add("save");
                    Stored = outputs;
                    return SaveError;
                },
                Target);
        }

        public FakeTarget Target { get; } = new();
        public OutputSettings Stored { get; private set; }
        public string? SaveError { get; set; }
        public OutputsApplier Applier { get; }
    }

    [Fact]
    public async Task Toggle_is_saved_and_sent_to_the_session_at_once()
    {
        var rig = new Rig();

        var change = await rig.Applier.SetDetailsAsync(true);

        Assert.Equal(new OutputSettings(true, true, true), change.Settings);
        Assert.False(change.Refused);
        Assert.Null(change.Error);
        Assert.Equal(change.Settings, rig.Stored);
        Assert.Equal([change.Settings], rig.Target.Sent);
        Assert.Equal(["save", "send"], rig.Target.Log);
    }

    [Fact]
    public async Task Each_switch_changes_only_its_own_output()
    {
        var rig = new Rig(new OutputSettings(true, false, true));

        await rig.Applier.SetAutoAnswerAsync(false);
        await rig.Applier.SetDetailsAsync(true);
        await rig.Applier.SetShortTextAsync(false);

        Assert.Equal(
            [new OutputSettings(true, false, false), new OutputSettings(true, true, false), new OutputSettings(false, true, false)],
            rig.Target.Sent);
        Assert.Equal(new OutputSettings(false, true, false), rig.Stored);
    }

    [Fact]
    public async Task Last_text_output_cannot_be_turned_off_and_nothing_is_saved_or_sent()
    {
        var rig = new Rig(new OutputSettings(true, false, true));

        var change = await rig.Applier.SetShortTextAsync(false);

        Assert.True(change.Refused);
        Assert.Equal(new OutputSettings(true, false, true), change.Settings);
        Assert.Equal(new OutputSettings(true, false, true), rig.Stored);
        Assert.Empty(rig.Target.Log);
    }

    [Fact]
    public async Task Details_cannot_be_turned_off_when_short_text_is_off()
    {
        var rig = new Rig(new OutputSettings(false, true, true));

        var change = await rig.Applier.SetDetailsAsync(false);

        Assert.True(change.Refused);
        Assert.True(change.Settings.Details);
        Assert.Empty(rig.Target.Log);
    }

    [Fact]
    public async Task Repeating_the_current_value_is_not_a_refusal_and_sends_nothing()
    {
        var rig = new Rig(new OutputSettings(true, true, false));

        var change = await rig.Applier.SetDetailsAsync(true);

        Assert.False(change.Refused);
        Assert.Null(change.Error);
        Assert.Empty(rig.Target.Log);
    }

    [Fact]
    public async Task Both_text_outputs_off_in_the_stored_file_are_normalized_before_the_change()
    {
        var rig = new Rig(new OutputSettings(false, false, true));

        var change = await rig.Applier.SetAutoAnswerAsync(false);

        Assert.Equal(new OutputSettings(true, false, false), change.Settings);
    }

    [Fact]
    public async Task Save_failure_is_reported_but_the_choice_still_reaches_the_session()
    {
        var rig = new Rig { SaveError = "Не удалось сохранить настройки: диск защищён" };

        var change = await rig.Applier.SetDetailsAsync(true);

        Assert.Equal("Не удалось сохранить настройки: диск защищён", change.Error);
        Assert.Single(rig.Target.Sent);
        Assert.True(rig.Target.Sent[0].Details);
    }

    [Fact]
    public async Task Send_failure_is_reported_and_the_choice_stays_saved()
    {
        var rig = new Rig();
        rig.Target.Failure = new InvalidOperationException("нет связи");

        var change = await rig.Applier.SetDetailsAsync(true);

        Assert.Contains("нет связи", change.Error);
        Assert.True(rig.Stored.Details);
    }

    [Fact]
    public async Task Fast_clicks_are_applied_in_the_order_of_clicking()
    {
        var rig = new Rig(new OutputSettings(true, false, false));
        rig.Target.Delay = TimeSpan.FromMilliseconds(30);

        var first = rig.Applier.SetDetailsAsync(true);
        var second = rig.Applier.SetAutoAnswerAsync(true);
        var third = rig.Applier.SetDetailsAsync(false);
        await Task.WhenAll(first, second, third);

        Assert.Equal(
            [new OutputSettings(true, true, false), new OutputSettings(true, true, true), new OutputSettings(true, false, true)],
            rig.Target.Sent);
        Assert.Equal(new OutputSettings(true, false, true), rig.Stored);
    }
}
