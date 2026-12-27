using System.Buffers.Binary;
using Session.Client.Core.Protocol;

namespace Session.Client.Tests;

/// <summary>Побайтовая проверка по эталонам shared/fixtures/protocol.</summary>
public class ProtocolFixtureTests
{
    private const string SessionId = "s_01JZK7F4N4E7Q3N2F7X5J4N5YV";

    // ---------- Бинарные кадры ----------

    [Fact]
    public void Mic20ms_packs_byte_for_byte()
    {
        var reference = Fixtures.Bytes("06_audio_mic_20ms.bin");
        var pcm = reference[AudioFrameCodec.HeaderSize..];

        var packed = AudioFrameCodec.Pack(new AudioFrame(AudioChannel.Mic, 0, 0, false, pcm));

        Assert.Equal(656, packed.Length);
        Assert.Equal(reference, packed);
    }

    [Fact]
    public void Remote40ms_with_max_seq_and_time_packs_byte_for_byte()
    {
        var reference = Fixtures.Bytes("07_audio_remote_40ms.bin");
        var pcm = reference[AudioFrameCodec.HeaderSize..];

        var packed = AudioFrameCodec.Pack(new AudioFrame(AudioChannel.Remote, uint.MaxValue, ulong.MaxValue, false, pcm));

        Assert.Equal(1296, packed.Length);
        Assert.Equal(reference, packed);
    }

    [Fact]
    public void Resync_frame_packs_byte_for_byte()
    {
        var reference = Fixtures.Bytes("08_audio_remote_resync_20ms.bin");
        var pcm = reference[AudioFrameCodec.HeaderSize..];

        var packed = AudioFrameCodec.Pack(new AudioFrame(AudioChannel.Remote, 42, 1_234_567_890UL, true, pcm));

        Assert.Equal(reference, packed);
        // Заголовок из fixtures/README.md: 01 01 01 00 2a 00 00 00 d2 02 96 49 00 00 00 00.
        Assert.Equal(
            new byte[] { 0x01, 0x01, 0x01, 0x00, 0x2a, 0x00, 0x00, 0x00, 0xd2, 0x02, 0x96, 0x49, 0x00, 0x00, 0x00, 0x00 },
            packed[..16]);
    }

    [Theory]
    [InlineData("06_audio_mic_20ms.bin", AudioChannel.Mic, 0u, 0UL, false, 640)]
    [InlineData("07_audio_remote_40ms.bin", AudioChannel.Remote, uint.MaxValue, ulong.MaxValue, false, 1280)]
    [InlineData("08_audio_remote_resync_20ms.bin", AudioChannel.Remote, 42u, 1_234_567_890UL, true, 640)]
    public void Fixture_unpacks_and_roundtrips(string file, AudioChannel channel, uint seq, ulong time, bool resync, int pcmBytes)
    {
        var reference = Fixtures.Bytes(file);

        var frame = AudioFrameCodec.Unpack(reference);

        Assert.Equal(channel, frame.Channel);
        Assert.Equal(seq, frame.Seq);
        Assert.Equal(time, frame.CaptureTimeUs);
        Assert.Equal(resync, frame.Resync);
        Assert.Equal(pcmBytes, frame.Pcm.Length);
        Assert.Equal(reference, AudioFrameCodec.Pack(frame));
    }

    [Fact]
    public void Header_is_little_endian_independent_of_struct_layout()
    {
        // Пример из §2.1: remote, seq=0x78563412, time=0x0102030405060708.
        var frame = new AudioFrame(AudioChannel.Remote, 0x78563412u, 0x0102030405060708UL, false, new byte[640]);

        var packed = AudioFrameCodec.Pack(frame);

        Assert.Equal(
            new byte[] { 0x01, 0x01, 0x00, 0x00, 0x12, 0x34, 0x56, 0x78, 0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x01 },
            packed[..16]);
        Assert.Equal(0x78563412u, BinaryPrimitives.ReadUInt32LittleEndian(packed.AsSpan(4)));
    }

    [Fact]
    public void Pcm_samples_are_signed_little_endian()
    {
        // Эталон 08: повторяются 0x0000, 0x7fff (LE: 00 00 ff 7f).
        var frame = AudioFrameCodec.Unpack(Fixtures.Bytes("08_audio_remote_resync_20ms.bin"));

        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(frame.Pcm.AsSpan(0)));
        Assert.Equal(short.MaxValue, BinaryPrimitives.ReadInt16LittleEndian(frame.Pcm.AsSpan(2)));
    }

    [Fact]
    public void Pack_rejects_invalid_pcm_sizes()
    {
        Assert.Throws<ArgumentException>(() => AudioFrameCodec.Pack(new AudioFrame(AudioChannel.Mic, 0, 0, false, new byte[639])));
        Assert.Throws<ArgumentException>(() => AudioFrameCodec.Pack(new AudioFrame(AudioChannel.Mic, 0, 0, false, new byte[320])));
        Assert.Throws<ArgumentException>(() => AudioFrameCodec.Pack(new AudioFrame(AudioChannel.Mic, 0, 0, false, new byte[1282])));
        Assert.Throws<ArgumentException>(() => AudioFrameCodec.Pack(new AudioFrame(AudioChannel.Mic, 0, 0, false, [])));
    }

    [Fact]
    public void Unpack_rejects_malformed_frames()
    {
        var good = Fixtures.Bytes("06_audio_mic_20ms.bin");

        Assert.Throws<ProtocolException>(() => AudioFrameCodec.Unpack(good[..10]));
        Assert.Throws<ProtocolException>(() => AudioFrameCodec.Unpack(Mutate(good, 0, 2)));    // версия
        Assert.Throws<ProtocolException>(() => AudioFrameCodec.Unpack(Mutate(good, 1, 2)));    // source
        Assert.Throws<ProtocolException>(() => AudioFrameCodec.Unpack(Mutate(good, 2, 2)));    // флаги
        Assert.Throws<ProtocolException>(() => AudioFrameCodec.Unpack(Mutate(good, 3, 1)));    // reserved
        Assert.Throws<ProtocolException>(() => AudioFrameCodec.Unpack(good[..^1]));            // нечётный PCM
        Assert.Throws<ProtocolException>(() => AudioFrameCodec.Unpack(good[..16]));            // нулевой PCM
    }

    private static byte[] Mutate(byte[] source, int index, byte value)
    {
        var copy = (byte[])source.Clone();
        copy[index] = value;
        return copy;
    }

    // ---------- JSON клиента: побайтово ----------

    [Fact]
    public void RequestAnswer_serializes_byte_for_byte()
    {
        var message = new RequestAnswerMessage(SessionId, "r_00000001", "u_remote_00000007");

        Assert.Equal(Fixtures.JsonBytes("01_request_answer.json"), ClientMessageWriter.Serialize(message));
    }

    [Fact]
    public void Optional_fields_are_omitted_never_null()
    {
        var json = ClientMessageWriter.SerializeToString(new RequestAnswerMessage(SessionId, "r_00000002"));

        Assert.Equal($"{{\"type\":\"request_answer\",\"session_id\":\"{SessionId}\",\"request_id\":\"r_00000002\"}}", json);
        Assert.DoesNotContain("null", json);
    }

    [Fact]
    public void Control_messages_match_spec_examples()
    {
        Assert.Equal(
            "{\"type\":\"hello\",\"version\":1,\"client\":\"Session.Client/1.0\"}",
            ClientMessageWriter.SerializeToString(new HelloMessage("Session.Client/1.0")));
        Assert.Equal(
            $"{{\"type\":\"start\",\"session_id\":\"{SessionId}\"}}",
            ClientMessageWriter.SerializeToString(new StartMessage(SessionId)));
        Assert.Equal(
            $"{{\"type\":\"set_outputs\",\"session_id\":\"{SessionId}\",\"short\":true,\"details\":false,\"voice\":false}}",
            ClientMessageWriter.SerializeToString(new SetOutputsMessage(SessionId, true, false, false)));
        Assert.Equal(
            "{\"type\":\"ping\",\"ping_id\":\"p_00000042\"}",
            ClientMessageWriter.SerializeToString(new PingMessage("p_00000042")));
        Assert.Equal(
            $"{{\"type\":\"pause\",\"session_id\":\"{SessionId}\"}}",
            ClientMessageWriter.SerializeToString(new PauseMessage(SessionId)));
        Assert.Equal(
            $"{{\"type\":\"resume\",\"session_id\":\"{SessionId}\"}}",
            ClientMessageWriter.SerializeToString(new ResumeMessage(SessionId)));
        Assert.Equal(
            $"{{\"type\":\"stop\",\"session_id\":\"{SessionId}\"}}",
            ClientMessageWriter.SerializeToString(new StopMessage(SessionId)));
    }

    [Fact]
    public void Writer_rejects_invalid_input()
    {
        Assert.Throws<ArgumentException>(() => ClientMessageWriter.Serialize(new SetOutputsMessage(SessionId, false, false, false)));
        Assert.Throws<ArgumentException>(() => ClientMessageWriter.Serialize(new StartMessage("bad id")));
        Assert.Throws<ArgumentException>(() => ClientMessageWriter.Serialize(new RequestAnswerMessage(SessionId, "x_1")));
        Assert.Throws<ArgumentException>(() => ClientMessageWriter.Serialize(new HelloMessage("")));
    }

    // ---------- JSON сервера: эталонный разбор ----------

    [Fact]
    public void HelloAck_fixture_parses()
    {
        var ack = Assert.IsType<HelloAck>(ServerMessageParser.Parse(Fixtures.JsonBytes("05_hello_ack.json")));

        Assert.Equal(1, ack.Version);
        Assert.Equal(SessionId, ack.SessionId);
        Assert.Equal(0UL, ack.ServerTimeUs);
        Assert.Equal("pcm16_mono_16000", ack.AudioFormat);
        Assert.Equal(20, ack.FrameMs);
        Assert.Equal(["request_answer", "set_outputs"], ack.Features.Order().ToArray());
        Assert.Equal(700, ack.VadPauseMs);
        Assert.Equal(30, ack.MaxAudioBufferS);
        Assert.Null(ack.AckSeq);
    }

    [Fact]
    public void TranscriptFinal_fixture_parses_with_cyrillic()
    {
        var m = Assert.IsType<TranscriptFinal>(ServerMessageParser.Parse(Fixtures.JsonBytes("02_transcript_final.json")));

        Assert.Equal(AudioChannel.Remote, m.Source);
        Assert.Equal("u_remote_00000007", m.UtteranceId);
        Assert.Equal("Когда будет готов ответ?", m.Text);
        Assert.Equal(1_000_000UL, m.TStartUs);
        Assert.Equal(2_610_000UL, m.TEndUs);
    }

    [Fact]
    public void AnswerStarted_fixture_parses()
    {
        var m = Assert.IsType<AnswerStarted>(ServerMessageParser.Parse(Fixtures.JsonBytes("03_answer_started.json")));

        Assert.Equal("r_00000001", m.RequestId);
        Assert.Equal("u_remote_00000007", m.UtteranceId);
        Assert.Equal("hotkey", m.Trigger);
    }

    [Fact]
    public void AnswerDelta_fixture_keeps_trailing_space()
    {
        var m = Assert.IsType<AnswerDelta>(ServerMessageParser.Parse(Fixtures.JsonBytes("04_answer_delta.json")));

        Assert.Equal(AnswerPart.Short, m.Part);
        Assert.Equal(0, m.Seq);
        Assert.Equal("Ответ будет ", m.Delta);
    }

    [Fact]
    public void Escaped_non_ascii_is_equivalent()
    {
        var m = Assert.IsType<AnswerDelta>(ServerMessageParser.Parse(
            $"{{\"type\":\"answer_delta\",\"session_id\":\"{SessionId}\",\"request_id\":\"r_1\",\"part\":\"short\",\"seq\":0,\"delta\":\"\\u041e\\u0442\\u0432\\u0435\\u0442 \"}}"));

        Assert.Equal("Ответ ", m.Delta);
    }

    // ---------- Остальные события ----------

    [Fact]
    public void Other_server_events_parse()
    {
        var partial = Assert.IsType<TranscriptPartial>(ServerMessageParser.Parse(
            $"{{\"type\":\"transcript_partial\",\"session_id\":\"{SessionId}\",\"source\":\"remote\",\"utterance_id\":\"u_remote_00000007\",\"text\":\"Какой срок\",\"t_start\":12000000,\"t_end\":13600000}}"));
        Assert.Equal("Какой срок", partial.Text);

        var done = Assert.IsType<AnswerDone>(ServerMessageParser.Parse(
            $"{{\"type\":\"answer_done\",\"session_id\":\"{SessionId}\",\"request_id\":\"r_00000001\",\"short\":\"Ответ.\"}}"));
        Assert.Equal("Ответ.", done.Short);
        Assert.Null(done.Details);
        Assert.False(done.Corrected);

        var cancelled = Assert.IsType<AnswerCancelled>(ServerMessageParser.Parse(
            $"{{\"type\":\"answer_cancelled\",\"session_id\":\"{SessionId}\",\"request_id\":\"r_00000000\",\"reason\":\"superseded\"}}"));
        Assert.Equal("superseded", cancelled.Reason);

        var asr = Assert.IsType<AsrStatusMessage>(ServerMessageParser.Parse(
            $"{{\"type\":\"asr_status\",\"session_id\":\"{SessionId}\",\"status\":\"ready\"}}"));
        Assert.Equal(AsrStatus.Ready, asr.Status);

        var error = Assert.IsType<ErrorMessage>(ServerMessageParser.Parse(
            $"{{\"type\":\"error\",\"session_id\":\"{SessionId}\",\"code\":\"llm_timeout\",\"message\":\"Модель не ответила вовремя\",\"retryable\":true,\"request_id\":\"r_00000001\"}}"));
        Assert.True(error.Retryable);
        Assert.Equal("r_00000001", error.RequestId);

        var pong = Assert.IsType<Pong>(ServerMessageParser.Parse(
            $"{{\"type\":\"pong\",\"session_id\":\"{SessionId}\",\"ping_id\":\"p_00000042\",\"ack_seq\":{{\"mic\":950,\"remote\":1550}}}}"));
        Assert.Equal(950u, pong.AckSeq!.Mic);
        Assert.Equal(1550u, pong.AckSeq.Remote);
    }

    [Fact]
    public void Pong_ack_channels_are_independent_and_absent_means_none()
    {
        var onlyRemote = Assert.IsType<Pong>(ServerMessageParser.Parse(
            $"{{\"type\":\"pong\",\"session_id\":\"{SessionId}\",\"ping_id\":\"p_1\",\"ack_seq\":{{\"remote\":80}}}}"));
        Assert.Null(onlyRemote.AckSeq!.Mic);
        Assert.Equal(80u, onlyRemote.AckSeq.Remote);

        var none = Assert.IsType<Pong>(ServerMessageParser.Parse(
            $"{{\"type\":\"pong\",\"session_id\":\"{SessionId}\",\"ping_id\":\"p_1\"}}"));
        Assert.Null(none.AckSeq);
    }

    [Fact]
    public void Gap_event_is_parsed_with_source_interval_and_reason()
    {
        // С этапа 3 gap разбирается и показывается в расшифровке (раньше был «известен, но не поддержан»).
        var gap = Assert.IsType<GapMessage>(ServerMessageParser.Parse(
            $"{{\"type\":\"gap\",\"session_id\":\"{SessionId}\",\"source\":\"remote\",\"t_start\":1,\"t_end\":2,\"reason\":\"seq_gap\"}}"));

        Assert.Equal(AudioChannel.Remote, gap.Source);
        Assert.Equal(1UL, gap.TStartUs);
        Assert.Equal(2UL, gap.TEndUs);
        Assert.Equal(GapReason.SeqGap, gap.Reason);
    }

    // ---------- Строгость ----------

    [Theory]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("{}")]
    [InlineData("{\"type\":5}")]
    [InlineData("{\"type\":\"unknown_event\"}")]
    [InlineData("not json")]
    [InlineData("{\"type\":\"asr_status\",\"session_id\":\"s_A\",\"status\":\"ready\",\"extra\":1}")]                       // неизвестное поле
    [InlineData("{\"type\":\"asr_status\",\"session_id\":\"s_A\",\"status\":\"ready\",\"message\":null}")]                   // null
    [InlineData("{\"type\":\"asr_status\",\"session_id\":\"s_A\",\"status\":\"broken\"}")]                                   // значение enum
    [InlineData("{\"type\":\"asr_status\",\"session_id\":\"A\",\"status\":\"ready\"}")]                                      // ID без префикса
    [InlineData("{\"type\":\"asr_status\",\"status\":\"ready\"}")]                                                          // нет session_id
    [InlineData("{\"type\":\"answer_delta\",\"session_id\":\"s_A\",\"request_id\":\"r_1\",\"part\":\"short\",\"seq\":\"0\",\"delta\":\"x\"}")]  // число строкой
    [InlineData("{\"type\":\"answer_delta\",\"session_id\":\"s_A\",\"request_id\":\"r_1\",\"part\":\"short\",\"seq\":0.5,\"delta\":\"x\"}")]  // дробное
    [InlineData("{\"type\":\"error\",\"code\":\"x\",\"message\":\"m\",\"retryable\":1}")]                                    // bool числом
    [InlineData("{\"type\":\"transcript_partial\",\"session_id\":\"s_A\",\"source\":\"mic\",\"utterance_id\":\"u_1\",\"text\":\"a\",\"t_start\":1,\"t_end\":2}")]  // partial только remote
    [InlineData("{\"type\":\"transcript_final\",\"session_id\":\"s_A\",\"source\":\"mic\",\"utterance_id\":\"u_1\",\"text\":\"a\",\"t_start\":2,\"t_end\":2}")]    // t_end <= t_start
    [InlineData("{\"type\":\"pong\",\"session_id\":\"s_A\",\"ping_id\":\"p_1\",\"ack_seq\":{}}")]                            // пустой ack
    [InlineData("{\"type\":\"pong\",\"session_id\":\"s_A\",\"ping_id\":\"p_1\",\"ack_seq\":{\"mic\":-1}}")]                  // отрицательный seq
    public void Parser_rejects_violations(string json)
    {
        Assert.Throws<ProtocolException>(() => ServerMessageParser.Parse(json));
    }

    [Theory]
    [InlineData("{\"type\":\"hello_ack\",\"version\":2,\"session_id\":\"s_A\",\"server_time_us\":0,\"audio_format\":\"pcm16_mono_16000\",\"frame_ms\":20,\"features\":[\"request_answer\"],\"vad_pause_ms\":700,\"max_audio_buffer_s\":30}")]
    [InlineData("{\"type\":\"hello_ack\",\"version\":1,\"session_id\":\"s_A\",\"server_time_us\":0,\"audio_format\":\"pcm16_mono_16000\",\"frame_ms\":30,\"features\":[\"request_answer\"],\"vad_pause_ms\":700,\"max_audio_buffer_s\":30}")]
    [InlineData("{\"type\":\"hello_ack\",\"version\":1,\"session_id\":\"s_A\",\"server_time_us\":0,\"audio_format\":\"pcm16_mono_16000\",\"frame_ms\":20,\"features\":[],\"vad_pause_ms\":700,\"max_audio_buffer_s\":30}")]
    [InlineData("{\"type\":\"hello_ack\",\"version\":1,\"session_id\":\"s_A\",\"server_time_us\":0,\"audio_format\":\"pcm16_mono_16000\",\"frame_ms\":20,\"features\":[\"set_outputs\",\"set_outputs\"],\"vad_pause_ms\":700,\"max_audio_buffer_s\":30}")]
    [InlineData("{\"type\":\"hello_ack\",\"version\":1,\"session_id\":\"s_A\",\"server_time_us\":0,\"audio_format\":\"pcm16_stereo\",\"frame_ms\":20,\"features\":[\"set_outputs\"],\"vad_pause_ms\":700,\"max_audio_buffer_s\":30}")]
    public void HelloAck_rejects_unsupported_parameters(string json)
    {
        Assert.Throws<ProtocolException>(() => ServerMessageParser.Parse(json));
    }

    [Fact]
    public void Oversized_message_is_rejected()
    {
        var big = new byte[ProtocolConstants.MaxTextMessageBytes + 1];

        Assert.Throws<ProtocolException>(() => ServerMessageParser.Parse(big));
    }
}
