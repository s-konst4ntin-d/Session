using System.Text.Json;
using Session.Client.Core.Assistant;
using Session.Client.Core.Audio;
using Session.Client.Core.Protocol;
using Session.Client.Core.Session;
using Session.Client.Core.Transport;
using Session.Client.Core.Voice;

namespace Session.Client.Tests;

/// <summary>Задача 12: переключатель «Голос» среди выводов, его хранение и настройки голоса.</summary>
public class VoiceOutputsTests
{
    // ---------- сочетания ----------

    [Fact]
    public void Voice_is_off_by_default()
    {
        Assert.False(OutputSettings.Default.Voice);
        Assert.False(new AppSettings().Voice);
        Assert.False(new AppSettings().Outputs.Voice);
    }

    [Fact]
    public void Seven_non_empty_combinations_are_valid_and_the_empty_one_is_fixed_to_short_text()
    {
        int valid = 0;
        for (int bits = 0; bits < 8; bits++)
        {
            var outputs = new OutputSettings(
                ShortText: (bits & 1) != 0, Details: (bits & 2) != 0, AutoAnswer: true, Voice: (bits & 4) != 0);

            var normalized = outputs.Normalize();
            if (bits == 0)
            {
                Assert.Equal(new OutputSettings(true, false, true, false), normalized);
                continue;
            }
            valid++;
            Assert.Same(outputs, normalized);                           // допустимое сочетание не меняется
            Assert.True(normalized.ShortText || normalized.Details || normalized.Voice);
        }
        Assert.Equal(7, valid);
    }

    [Fact]
    public void All_three_outputs_cannot_be_switched_off_one_by_one()
    {
        var all = new OutputSettings(true, true, false, true);

        var twoOff = all.WithShortText(false).WithDetails(false);       // остался один голос
        Assert.Equal(new OutputSettings(false, false, false, true), twoOff);
        Assert.Equal(twoOff, twoOff.WithVoice(false));                  // последний выключить нельзя

        var onlyShort = all.WithDetails(false).WithVoice(false);
        Assert.Equal(onlyShort, onlyShort.WithShortText(false));

        var onlyDetails = all.WithShortText(false).WithVoice(false);
        Assert.Equal(onlyDetails, onlyDetails.WithDetails(false));
    }

    [Fact]
    public void Each_switch_changes_only_its_own_output_and_not_the_auto_answer()
    {
        var outputs = OutputSettings.Default;

        var withVoice = outputs.WithVoice(true);
        Assert.Equal(new OutputSettings(true, false, true, true), withVoice);
        Assert.Equal(new OutputSettings(false, false, true, true), withVoice.WithShortText(false));      // только голос
        Assert.Equal(new OutputSettings(true, false, true, false), withVoice.WithVoice(false));
    }

    [Fact]
    public void Voice_only_still_shows_the_short_text_on_screen_but_details_only_does_not()
    {
        Assert.True(new OutputSettings(false, false, true, true).ShowsShortText);
        Assert.True(OutputSettings.Default.ShowsShortText);
        Assert.False(new OutputSettings(false, true, true, true).ShowsShortText);
        Assert.False(new OutputSettings(false, true, true).ShowsShortText);
    }

    // ---------- панель ----------

    private static PanelView Panel(SessionState state, OutputSettings outputs) =>
        PanelViewBuilder.Build(
            new ControllerSnapshot(RunPhase.Running, new SourceStatus(SourceHealth.Ok), new SourceStatus(SourceHealth.Ok), "Telegram", null),
            state.Snapshot,
            outputs);

    [Fact]
    public void Voice_only_panel_shows_the_short_answer_while_it_arrives_and_when_done()
    {
        var state = new SessionState();
        state.OnSessionEstablished(new HelloAck(1, "s_A", 0, "pcm16_mono_16000", 20, FakeSocket.Stage2Features, 700, 30, null));
        state.BeginAnswerRequest("r_00000001");
        state.Apply(new AnswerStarted("s_A", "r_00000001", "u_remote_1", "hotkey"));
        state.Apply(new AnswerDelta("s_A", "r_00000001", AnswerPart.Short, 0, "Завтра."));
        var voiceOnly = new OutputSettings(false, false, true, true);

        Assert.Equal("Завтра.", Panel(state, voiceOnly).AnswerText);

        state.Apply(new AnswerDone("s_A", "r_00000001", "Завтра.", null, false, false));
        var view = Panel(state, voiceOnly);
        Assert.Equal("Завтра.", view.AnswerText);
        Assert.False(view.HasDetails);
        Assert.False(view.DetailsStartExpanded);
    }

    // ---------- настройки ----------

    [Fact]
    public void Voice_settings_have_defaults_and_old_files_still_load()
    {
        using var dir = new TempDir();
        string path = dir.File("settings.json");
        File.WriteAllText(path, "{\"ServerAddress\":\"assistant.example.com\",\"ShortText\":true,\"Details\":false,\"AutoAnswer\":true}");

        var settings = new JsonSettingsStore(path).Load();

        Assert.False(settings.Voice);
        Assert.Null(settings.VoiceName);
        Assert.Null(settings.VoiceDeviceId);
        Assert.Equal(1, settings.VoiceRate);
        Assert.Equal(VoicePreferences.Default, settings.VoicePrefs);
    }

    [Fact]
    public void Voice_settings_are_saved_and_loaded_back_without_the_computed_properties()
    {
        using var dir = new TempDir();
        string path = dir.File("settings.json");
        var store = new JsonSettingsStore(path);

        store.Save(new AppSettings { Voice = true, VoiceName = "Microsoft Irina Desktop", VoiceRate = 3, VoiceDeviceId = "{0.0.0.00000000}.{abc}" });

        var loaded = store.Load();
        Assert.True(loaded.Outputs.Voice);
        Assert.Equal(new VoicePreferences("Microsoft Irina Desktop", 3, "{0.0.0.00000000}.{abc}"), loaded.VoicePrefs);
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        Assert.True(json.RootElement.GetProperty("Voice").GetBoolean());
        Assert.Equal(3, json.RootElement.GetProperty("VoiceRate").GetInt32());
        Assert.False(json.RootElement.TryGetProperty("VoicePrefs", out _));
        Assert.False(json.RootElement.TryGetProperty("Outputs", out _));
    }

    [Theory]
    [InlineData(99, 4)]
    [InlineData(5, 4)]
    [InlineData(4, 4)]
    [InlineData(0, 0)]
    [InlineData(-2, -2)]
    [InlineData(-9, -2)]
    public void Speech_rate_is_kept_within_minus_two_and_plus_four(int stored, int expected)
    {
        Assert.Equal(expected, new AppSettings { VoiceRate = stored }.VoicePrefs.Rate);
        Assert.Equal(expected, VoicePreferences.ClampRate(stored));
    }

    [Fact]
    public void Hand_edited_file_with_every_output_off_gives_short_text()
    {
        using var dir = new TempDir();
        string path = dir.File("settings.json");
        File.WriteAllText(path, "{\"ShortText\":false,\"Details\":false,\"Voice\":false}");

        Assert.Equal(new OutputSettings(true, false, true, false), new JsonSettingsStore(path).Load().Outputs);
    }

    // ---------- применение переключателя в момент клика ----------

    private sealed class Target : IOutputsTarget
    {
        public List<OutputSettings> Sent { get; } = [];

        public Task SetOutputsAsync(OutputSettings outputs)
        {
            Sent.Add(outputs);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Voice_switch_is_saved_and_sent_at_once()
    {
        var stored = OutputSettings.Default;
        var target = new Target();
        var applier = new OutputsApplier(() => stored, s => { stored = s; return null; }, target);

        var change = await applier.SetVoiceAsync(true);

        Assert.False(change.Refused);
        Assert.Null(change.Error);
        Assert.Equal(new OutputSettings(true, false, true, true), stored);
        Assert.Equal([stored], target.Sent);
    }

    [Fact]
    public async Task Voice_can_be_the_only_output_and_then_it_cannot_be_switched_off()
    {
        var stored = new OutputSettings(true, false, true, true);
        var target = new Target();
        var applier = new OutputsApplier(() => stored, s => { stored = s; return null; }, target);

        await applier.SetShortTextAsync(false);
        Assert.Equal(new OutputSettings(false, false, true, true), stored);

        var refused = await applier.SetVoiceAsync(false);

        Assert.True(refused.Refused);
        Assert.True(stored.Voice);
        Assert.Single(target.Sent);                                    // отказ ничего не отправил
    }

    [Fact]
    public async Task Short_text_and_details_cannot_be_the_last_ones_off_when_voice_is_off()
    {
        var stored = new OutputSettings(true, false, true, false);
        var applier = new OutputsApplier(() => stored, s => { stored = s; return null; }, new Target());

        Assert.True((await applier.SetShortTextAsync(false)).Refused);
        Assert.True(stored.ShortText);
    }

    // ---------- уровень для озвучивания ----------

    [Fact]
    public void Activity_level_is_read_independently_of_the_indicator_level()
    {
        var options = new SessionConnectionOptions(new Uri("wss://assistant.example/ws"), () => "tok")
        {
            PingInterval = TimeSpan.FromMinutes(10),
            ServerSilenceTimeout = TimeSpan.FromMinutes(10),
        };
        var client = new SessionClient(options, () => new FakeSocket(), new FakeClock());
        var remote = new FakeAudioSource(AudioChannel.Remote);
        client.AttachSource(remote);

        remote.Push(1600, level: 8000);
        var indicator = client.TakeLevel(AudioChannel.Remote);              // индикатор забрал свой уровень
        var activity = client.TakeActivityLevel(AudioChannel.Remote);       // планировщик голоса свой не потерял
        var again = client.TakeActivityLevel(AudioChannel.Remote);

        Assert.True(indicator.Peak > 0.2);
        Assert.True(activity.Peak > 0.2);
        Assert.True(activity.RmsDbfs > SpeechScheduler.DefaultThresholdDbfs);
        Assert.Equal(LevelReading.Silence, again);                          // без новых данных — тишина
        Assert.Equal(LevelReading.Silence, client.TakeActivityLevel(AudioChannel.Mic));
    }
}
