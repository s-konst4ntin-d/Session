using Session.Client.Core.Voice;

namespace Session.Client.Tests;

/// <summary>Игровое время: <see cref="SpeechScheduler"/> берёт его из TimeProvider.</summary>
internal sealed class VoiceClock : TimeProvider
{
    private long _ms;

    public override long TimestampFrequency => 1000;

    public override long GetTimestamp() => Interlocked.Read(ref _ms);

    public void Advance(int ms) => Interlocked.Add(ref _ms, ms);
}

/// <summary>Плеер без звука: запоминает, что ему велели говорить и прерывать.</summary>
internal sealed class FakeSpeechPlayer : ISpeechPlayer
{
    public List<(long Ticket, string Text)> Started { get; } = [];

    public int Cancels { get; private set; }

    public event Action<long, string?>? Finished;

    public void Start(long ticket, string text) => Started.Add((ticket, text));

    public void Cancel() => Cancels++;

    public void Finish(long ticket, string? error = null) => Finished?.Invoke(ticket, error);
}

/// <summary>Задача 12: когда говорить и когда замолчать (пауза собеседника ≥ 700 мс, его речь ≥ 150 мс), замена и повтор ответа.</summary>
public class SpeechSchedulerTests
{
    private const double Quiet = -80;     // ниже порога −50 dBFS
    private const double Loud = -30;      // речь собеседника
    private const int Step = 50;          // период замера уровня

    private sealed class Rig
    {
        public readonly FakeSpeechPlayer Player = new();
        public readonly VoiceClock Clock = new();
        public readonly SpeechScheduler Scheduler;

        public Rig(bool enabled = true)
        {
            Scheduler = new SpeechScheduler(Player, Clock);
            Scheduler.SetEnabled(enabled);
        }

        /// <summary>Замеры уровня каждые 50 мс в течение <paramref name="ms"/> (первый замер — в текущий момент).</summary>
        public void Level(double dbfs, int ms)
        {
            for (int elapsed = 0; elapsed < ms; elapsed += Step)
            {
                Scheduler.ObserveLevel(dbfs);
                Clock.Advance(Step);
            }
        }

        public void Observe(double dbfs) => Scheduler.ObserveLevel(dbfs);
    }

    // ---------- когда начинать ----------

    [Fact]
    public void Starts_only_after_700_ms_of_continuous_quiet()
    {
        var rig = new Rig();
        rig.Scheduler.Offer("k1", "Ответ.");

        rig.Level(Quiet, 700);                         // замеры в 0…650 мс тишины
        Assert.Empty(rig.Player.Started);

        rig.Observe(Quiet);                            // замер на 700-й миллисекунде
        var started = Assert.Single(rig.Player.Started);
        Assert.Equal("Ответ.", started.Text);
        Assert.True(rig.Scheduler.IsSpeaking);
    }

    [Fact]
    public void Waits_while_the_interlocutor_talks_and_starts_after_his_pause()
    {
        var rig = new Rig();
        rig.Level(Loud, 2000);
        rig.Scheduler.Offer("k1", "Ответ.");

        rig.Level(Loud, 3000);
        Assert.Empty(rig.Player.Started);
        Assert.True(rig.Scheduler.HasPending);

        rig.Level(Quiet, 700);
        Assert.Empty(rig.Player.Started);
        rig.Observe(Quiet);
        Assert.Single(rig.Player.Started);
        Assert.False(rig.Scheduler.HasPending);
    }

    [Fact]
    public void A_short_burst_of_sound_restarts_the_quiet_countdown()
    {
        var rig = new Rig();
        rig.Scheduler.Offer("k1", "Ответ.");

        rig.Level(Quiet, 600);
        rig.Level(Loud, Step);                         // один громкий замер
        rig.Level(Quiet, 700);                         // замеры 0…650 мс новой тишины: 700 мс ещё нет
        Assert.Empty(rig.Player.Started);

        rig.Observe(Quiet);                            // 700 мс от конца всплеска
        Assert.Single(rig.Player.Started);
    }

    [Fact]
    public void Answer_offered_after_a_long_pause_starts_at_once()
    {
        var rig = new Rig();
        rig.Level(Quiet, 2000);

        rig.Scheduler.Offer("k1", "Ответ.");

        Assert.Single(rig.Player.Started);
    }

    [Fact]
    public void Level_exactly_at_the_threshold_counts_as_quiet()
    {
        var rig = new Rig();
        rig.Scheduler.Offer("k1", "Ответ.");

        rig.Level(SpeechScheduler.DefaultThresholdDbfs, 800);

        Assert.Single(rig.Player.Started);
    }

    // ---------- когда замолчать ----------

    [Fact]
    public void Speech_of_the_interlocutor_for_150_ms_stops_the_voice()
    {
        var rig = new Rig();
        rig.Level(Quiet, 1000);
        rig.Scheduler.Offer("k1", "Ответ.");
        Assert.True(rig.Scheduler.IsSpeaking);

        rig.Level(Loud, 150);                          // замеры в 0, 50, 100 мс речи
        Assert.True(rig.Scheduler.IsSpeaking);
        Assert.Equal(0, rig.Player.Cancels);

        rig.Observe(Loud);                             // 150 мс речи
        Assert.False(rig.Scheduler.IsSpeaking);
        Assert.Equal(1, rig.Player.Cancels);
    }

    [Fact]
    public void A_burst_shorter_than_150_ms_does_not_interrupt()
    {
        var rig = new Rig();
        rig.Level(Quiet, 1000);
        rig.Scheduler.Offer("k1", "Ответ.");

        rig.Level(Loud, 100);                          // два громких замера
        rig.Level(Quiet, 200);
        rig.Level(Loud, 100);

        Assert.True(rig.Scheduler.IsSpeaking);
        Assert.Equal(0, rig.Player.Cancels);
    }

    [Fact]
    public void Interrupted_answer_is_not_repeated_after_the_interlocutor_falls_silent()
    {
        var rig = new Rig();
        rig.Level(Quiet, 1000);
        rig.Scheduler.Offer("k1", "Ответ.");
        rig.Level(Loud, 300);                          // перебили

        rig.Level(Quiet, 3000);
        rig.Scheduler.Offer("k1", "Ответ.");           // тот же ответ при очередной перерисовке панели
        rig.Level(Quiet, 1000);

        Assert.Single(rig.Player.Started);
        Assert.False(rig.Scheduler.IsSpeaking);
        Assert.False(rig.Scheduler.HasPending);
    }

    [Fact]
    public void Speech_before_the_start_drops_nothing_and_the_answer_waits_for_the_pause()
    {
        var rig = new Rig();
        rig.Scheduler.Offer("k1", "Ответ.");

        rig.Level(Loud, 1000);                         // голос ещё не начинал: прерывать нечего

        Assert.True(rig.Scheduler.HasPending);
        Assert.Equal(0, rig.Player.Cancels);
    }

    // ---------- замена ответа ----------

    [Fact]
    public void New_answer_while_speaking_interrupts_and_the_latest_one_is_spoken()
    {
        var rig = new Rig();
        rig.Level(Quiet, 1000);
        rig.Scheduler.Offer("k1", "Первый.");

        rig.Scheduler.Offer("k2", "Второй.");

        Assert.Equal(1, rig.Player.Cancels);
        Assert.Equal(["Первый.", "Второй."], rig.Player.Started.Select(s => s.Text).ToArray());
        Assert.NotEqual(rig.Player.Started[0].Ticket, rig.Player.Started[1].Ticket);
        Assert.True(rig.Scheduler.IsSpeaking);
    }

    [Fact]
    public void New_answer_replaces_the_one_that_is_still_waiting_for_the_pause()
    {
        var rig = new Rig();
        rig.Level(Loud, 500);
        rig.Scheduler.Offer("k1", "Первый.");
        rig.Scheduler.Offer("k2", "Второй.");

        rig.Level(Quiet, 800);

        var started = Assert.Single(rig.Player.Started);
        Assert.Equal("Второй.", started.Text);
    }

    [Fact]
    public void Updated_text_of_the_waiting_answer_is_used()
    {
        var rig = new Rig();
        rig.Level(Loud, 500);
        rig.Scheduler.Offer("k1", "Часть.");
        rig.Scheduler.Offer("k1", "Часть и конец.");

        rig.Level(Quiet, 800);

        Assert.Equal("Часть и конец.", Assert.Single(rig.Player.Started).Text);
    }

    [Fact]
    public void Stale_finish_of_an_interrupted_utterance_does_not_end_the_new_one()
    {
        var rig = new Rig();
        rig.Level(Quiet, 1000);
        rig.Scheduler.Offer("k1", "Первый.");
        var first = rig.Player.Started[0].Ticket;
        rig.Scheduler.Offer("k2", "Второй.");
        var second = rig.Player.Started[1].Ticket;

        rig.Player.Finish(first);
        Assert.True(rig.Scheduler.IsSpeaking);

        rig.Player.Finish(second);
        Assert.False(rig.Scheduler.IsSpeaking);
    }

    [Fact]
    public void Another_current_answer_interrupts_the_voice_at_once_without_waiting_for_the_new_text()
    {
        var rig = new Rig();
        rig.Level(Quiet, 1000);
        rig.Scheduler.Offer("k1", "Первый.");

        rig.Scheduler.SetCurrentAnswer("k1");          // тот же ответ: говорим дальше
        Assert.True(rig.Scheduler.IsSpeaking);

        rig.Scheduler.SetCurrentAnswer("k2");          // начался другой ответ
        Assert.False(rig.Scheduler.IsSpeaking);
        Assert.Equal(1, rig.Player.Cancels);
    }

    [Fact]
    public void Another_current_answer_removes_the_waiting_one()
    {
        var rig = new Rig();
        rig.Level(Loud, 500);
        rig.Scheduler.Offer("k1", "Первый.");

        rig.Scheduler.SetCurrentAnswer("k2");
        rig.Level(Quiet, 1000);

        Assert.Empty(rig.Player.Started);
        Assert.False(rig.Scheduler.HasPending);
    }

    // ---------- повтор ----------

    [Fact]
    public void The_same_answer_is_not_spoken_twice()
    {
        var rig = new Rig();
        rig.Level(Quiet, 1000);
        rig.Scheduler.Offer("k1", "Ответ.");
        rig.Player.Finish(rig.Player.Started[0].Ticket);

        rig.Scheduler.Offer("k1", "Ответ.");
        rig.Level(Quiet, 1000);

        Assert.Single(rig.Player.Started);
    }

    [Fact]
    public void The_same_answer_is_not_started_again_while_it_is_being_spoken()
    {
        var rig = new Rig();
        rig.Level(Quiet, 1000);
        rig.Scheduler.Offer("k1", "Ответ.");

        rig.Scheduler.Offer("k1", "Ответ.");

        Assert.Single(rig.Player.Started);
        Assert.Equal(0, rig.Player.Cancels);
    }

    [Fact]
    public void Blank_text_is_ignored()
    {
        var rig = new Rig();
        rig.Level(Quiet, 1000);

        rig.Scheduler.Offer("k1", "   ");

        Assert.Empty(rig.Player.Started);
        Assert.False(rig.Scheduler.HasPending);
    }

    [Fact]
    public void Reset_forgets_spoken_answers_for_a_new_session()
    {
        var rig = new Rig();
        rig.Level(Quiet, 1000);
        rig.Scheduler.Offer("k1", "Ответ.");
        rig.Player.Finish(rig.Player.Started[0].Ticket);

        rig.Scheduler.Reset();
        rig.Scheduler.Offer("k1", "Ответ новой сессии.");

        Assert.Equal(2, rig.Player.Started.Count);
    }

    // ---------- «Голос» выключен, «Стоп голоса» ----------

    [Fact]
    public void Disabled_voice_speaks_nothing()
    {
        var rig = new Rig(enabled: false);
        rig.Level(Quiet, 1000);

        rig.Scheduler.Offer("k1", "Ответ.");
        rig.Level(Quiet, 2000);

        Assert.Empty(rig.Player.Started);
        Assert.False(rig.Scheduler.HasPending);
    }

    [Fact]
    public void Answer_received_while_voice_was_off_is_not_spoken_after_switching_it_on()
    {
        var rig = new Rig(enabled: false);
        rig.Level(Quiet, 1000);
        rig.Scheduler.Offer("k1", "Старый ответ.");

        rig.Scheduler.SetEnabled(true);
        rig.Scheduler.Offer("k1", "Старый ответ.");
        rig.Level(Quiet, 1000);
        Assert.Empty(rig.Player.Started);

        rig.Scheduler.Offer("k2", "Новый ответ.");
        Assert.Equal("Новый ответ.", Assert.Single(rig.Player.Started).Text);
    }

    [Fact]
    public void Switching_the_voice_off_stops_the_current_utterance_and_drops_the_waiting_answer()
    {
        var rig = new Rig();
        rig.Level(Quiet, 1000);
        rig.Scheduler.Offer("k1", "Ответ.");

        rig.Scheduler.SetEnabled(false);

        Assert.False(rig.Scheduler.IsSpeaking);
        Assert.Equal(1, rig.Player.Cancels);

        rig.Scheduler.SetEnabled(true);
        rig.Level(Loud, 300);
        rig.Scheduler.Offer("k2", "Второй.");
        rig.Scheduler.SetEnabled(false);
        Assert.False(rig.Scheduler.HasPending);
    }

    [Fact]
    public void Stop_interrupts_the_utterance_and_the_answer_is_not_repeated()
    {
        var rig = new Rig();
        rig.Level(Quiet, 1000);
        rig.Scheduler.Offer("k1", "Ответ.");

        rig.Scheduler.Stop();
        rig.Scheduler.Offer("k1", "Ответ.");
        rig.Level(Quiet, 2000);

        Assert.False(rig.Scheduler.IsSpeaking);
        Assert.Equal(1, rig.Player.Cancels);
        Assert.Single(rig.Player.Started);
    }

    // ---------- ошибки ----------

    [Fact]
    public void Player_error_is_kept_until_the_next_utterance_starts()
    {
        var rig = new Rig();
        rig.Level(Quiet, 1000);
        rig.Scheduler.Offer("k1", "Ответ.");

        rig.Player.Finish(rig.Player.Started[0].Ticket, "Не удалось озвучить ответ: нет голоса");
        Assert.False(rig.Scheduler.IsSpeaking);
        Assert.Equal("Не удалось озвучить ответ: нет голоса", rig.Scheduler.LastError);

        rig.Scheduler.Offer("k2", "Второй.");
        Assert.Null(rig.Scheduler.LastError);
    }

    [Fact]
    public void Error_of_an_interrupted_utterance_is_not_shown()
    {
        var rig = new Rig();
        rig.Level(Quiet, 1000);
        rig.Scheduler.Offer("k1", "Первый.");
        var first = rig.Player.Started[0].Ticket;
        rig.Scheduler.Offer("k2", "Второй.");

        rig.Player.Finish(first, "ошибка прерванного");

        Assert.Null(rig.Scheduler.LastError);
    }
}
