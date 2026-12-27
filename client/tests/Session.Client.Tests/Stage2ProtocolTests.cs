using Session.Client.Core.Protocol;

namespace Session.Client.Tests;

/// <summary>Задача 10: разбор и запись сообщений этапа 2 (shared/protocol.md §4, §5.2, §5.3).</summary>
public class Stage2ProtocolTests
{
    private const string Sid = "s_A";

    private static string Json(string body) => $"{{\"session_id\":\"{Sid}\",{body}}}";

    // ---------- search_status ----------

    [Theory]
    [InlineData("started", SearchStatusKind.Started)]
    [InlineData("completed", SearchStatusKind.Completed)]
    [InlineData("empty", SearchStatusKind.Empty)]
    [InlineData("failed", SearchStatusKind.Failed)]
    [InlineData("cancelled", SearchStatusKind.Cancelled)]
    public void Search_status_values_parse(string status, SearchStatusKind expected)
    {
        var m = Assert.IsType<SearchStatusMessage>(ServerMessageParser.Parse(
            Json($"\"type\":\"search_status\",\"request_id\":\"r_auto_00000001\",\"status\":\"{status}\"")));

        Assert.Equal(expected, m.Status);
        Assert.Equal("r_auto_00000001", m.RequestId);
        Assert.Null(m.Query);
        Assert.Null(m.Message);
    }

    [Fact]
    public void Search_status_keeps_query_and_failure_message()
    {
        var started = Assert.IsType<SearchStatusMessage>(ServerMessageParser.Parse(
            Json("\"type\":\"search_status\",\"request_id\":\"r_1\",\"status\":\"started\",\"query\":\"сроки миграции PostgreSQL\"")));
        var failed = Assert.IsType<SearchStatusMessage>(ServerMessageParser.Parse(
            Json("\"type\":\"search_status\",\"request_id\":\"r_1\",\"status\":\"failed\",\"message\":\"Поиск временно недоступен\"")));

        Assert.Equal("сроки миграции PostgreSQL", started.Query);
        Assert.Equal("Поиск временно недоступен", failed.Message);
    }

    [Theory]
    [InlineData("\"type\":\"search_status\",\"request_id\":\"r_1\",\"status\":\"running\"")]               // значение enum
    [InlineData("\"type\":\"search_status\",\"request_id\":\"r_1\",\"status\":\"started\",\"extra\":1")]     // неизвестное поле
    [InlineData("\"type\":\"search_status\",\"request_id\":\"r_1\",\"status\":\"failed\",\"message\":null")]  // null
    [InlineData("\"type\":\"search_status\",\"status\":\"started\"")]                                        // нет request_id
    [InlineData("\"type\":\"search_status\",\"request_id\":\"x_1\",\"status\":\"started\"")]                  // ID без префикса
    public void Search_status_violations_are_rejected(string body)
    {
        Assert.Throws<ProtocolException>(() => ServerMessageParser.Parse(Json(body)));
    }

    // ---------- sources ----------

    [Fact]
    public void Sources_parse_with_titles_urls_and_snippets()
    {
        var m = Assert.IsType<SourcesMessage>(ServerMessageParser.Parse(Json(
            "\"type\":\"sources\",\"request_id\":\"r_1\",\"items\":[" +
            "{\"title\":\"Документация\",\"url\":\"https://example.com/doc\",\"snippet\":\"Краткий фрагмент.\"}," +
            "{\"title\":\"Статья\",\"url\":\"http://example.org/a?b=1\",\"snippet\":\"\"}]")));

        Assert.Equal(2, m.Items.Count);
        Assert.Equal(new SourceItem("Документация", "https://example.com/doc", "Краткий фрагмент."), m.Items[0]);
        Assert.Equal("http://example.org/a?b=1", m.Items[1].Url);
    }

    [Fact]
    public void Empty_sources_list_is_valid_and_missing_snippet_is_empty_text()
    {
        var none = Assert.IsType<SourcesMessage>(ServerMessageParser.Parse(Json(
            "\"type\":\"sources\",\"request_id\":\"r_1\",\"items\":[]")));
        var noSnippet = Assert.IsType<SourcesMessage>(ServerMessageParser.Parse(Json(
            "\"type\":\"sources\",\"request_id\":\"r_1\",\"items\":[{\"title\":\"T\",\"url\":\"https://e.com/\"}]")));

        Assert.Empty(none.Items);
        Assert.Equal("", noSnippet.Items[0].Snippet);
    }

    [Fact]
    public void More_than_five_sources_are_rejected()
    {
        string items = string.Join(',', Enumerable.Range(0, 6).Select(i => $"{{\"title\":\"T{i}\",\"url\":\"https://e.com/{i}\"}}"));

        Assert.Throws<ProtocolException>(() => ServerMessageParser.Parse(Json(
            $"\"type\":\"sources\",\"request_id\":\"r_1\",\"items\":[{items}]")));
    }

    [Theory]
    [InlineData("{\"title\":\"T\",\"url\":\"ftp://example.com/file\"}")]
    [InlineData("{\"title\":\"T\",\"url\":\"javascript:alert(1)\"}")]
    [InlineData("{\"title\":\"T\",\"url\":\"file:///C:/Windows/notepad.exe\"}")]
    [InlineData("{\"title\":\"T\",\"url\":\"/relative/path\"}")]
    [InlineData("{\"title\":\"T\",\"url\":\"https://user:secret@example.com/\"}")]
    [InlineData("{\"title\":\"\",\"url\":\"https://example.com/\"}")]
    [InlineData("{\"title\":\"T\"}")]
    [InlineData("{\"title\":\"T\",\"url\":\"https://example.com/\",\"extra\":1}")]
    [InlineData("{\"title\":\"T\",\"url\":\"https://example.com/\",\"snippet\":null}")]
    [InlineData("\"текст\"")]
    public void Sources_with_unsafe_or_malformed_items_are_rejected(string item)
    {
        Assert.Throws<ProtocolException>(() => ServerMessageParser.Parse(Json(
            $"\"type\":\"sources\",\"request_id\":\"r_1\",\"items\":[{item}]")));
    }

    [Fact]
    public void Sources_without_items_or_with_extra_field_are_rejected()
    {
        Assert.Throws<ProtocolException>(() => ServerMessageParser.Parse(Json("\"type\":\"sources\",\"request_id\":\"r_1\"")));
        Assert.Throws<ProtocolException>(() => ServerMessageParser.Parse(Json(
            "\"type\":\"sources\",\"request_id\":\"r_1\",\"items\":[],\"extra\":true")));
    }

    // ---------- answer_done / answer_cancelled ----------

    [Fact]
    public void Answer_done_carries_details_and_flags()
    {
        var m = Assert.IsType<AnswerDone>(ServerMessageParser.Parse(Json(
            "\"type\":\"answer_done\",\"request_id\":\"r_1\",\"short\":\"Кратко.\",\"details\":\"Подробно.\",\"corrected\":true,\"without_sources\":false")));

        Assert.Equal("Подробно.", m.Details);
        Assert.True(m.Corrected);
        Assert.False(m.WithoutSources);
    }

    [Fact]
    public void Answer_done_without_sources_flag_parses()
    {
        var m = Assert.IsType<AnswerDone>(ServerMessageParser.Parse(Json(
            "\"type\":\"answer_done\",\"request_id\":\"r_1\",\"short\":\"Кратко.\",\"without_sources\":true")));

        Assert.True(m.WithoutSources);
        Assert.Null(m.Details);
    }

    [Fact]
    public void Auto_answer_started_and_not_needed_cancel_parse()
    {
        var started = Assert.IsType<AnswerStarted>(ServerMessageParser.Parse(Json(
            "\"type\":\"answer_started\",\"request_id\":\"r_auto_00000001\",\"utterance_id\":\"u_remote_00000007\",\"trigger\":\"auto\"")));
        var cancelled = Assert.IsType<AnswerCancelled>(ServerMessageParser.Parse(Json(
            "\"type\":\"answer_cancelled\",\"request_id\":\"r_auto_00000001\",\"reason\":\"not_needed\"")));
        var details = Assert.IsType<AnswerDelta>(ServerMessageParser.Parse(Json(
            "\"type\":\"answer_delta\",\"request_id\":\"r_auto_00000001\",\"part\":\"details\",\"seq\":0,\"delta\":\"Подробно \"")));

        Assert.Equal("auto", started.Trigger);
        Assert.Equal("not_needed", cancelled.Reason);
        Assert.Equal(AnswerPart.Details, details.Part);
    }

    [Fact]
    public void Stage2_features_in_hello_ack_parse()
    {
        var ack = Assert.IsType<HelloAck>(ServerMessageParser.Parse(FakeSocket.HelloAckJson(Sid, features: FakeSocket.Stage2Features)));

        Assert.Equal(["request_answer", "set_outputs", "auto_answer", "search"], ack.Features);
    }

    // ---------- сообщения клиента ----------

    [Fact]
    public void Set_outputs_writes_auto_answer_only_when_set()
    {
        Assert.Equal(
            $"{{\"type\":\"set_outputs\",\"session_id\":\"{Sid}\",\"short\":true,\"details\":true,\"voice\":false,\"auto_answer\":true}}",
            ClientMessageWriter.SerializeToString(new SetOutputsMessage(Sid, true, true, false, true)));
        Assert.Equal(
            $"{{\"type\":\"set_outputs\",\"session_id\":\"{Sid}\",\"short\":false,\"details\":true,\"voice\":false,\"auto_answer\":false}}",
            ClientMessageWriter.SerializeToString(new SetOutputsMessage(Sid, false, true, false, false)));
        Assert.Equal(
            $"{{\"type\":\"set_outputs\",\"session_id\":\"{Sid}\",\"short\":true,\"details\":false,\"voice\":false}}",
            ClientMessageWriter.SerializeToString(new SetOutputsMessage(Sid, true, false, false)));
    }

    [Fact]
    public void Retry_search_writes_session_and_request_id()
    {
        Assert.Equal(
            $"{{\"type\":\"retry_search\",\"session_id\":\"{Sid}\",\"request_id\":\"r_00000001\"}}",
            ClientMessageWriter.SerializeToString(new RetrySearchMessage(Sid, "r_00000001")));
        Assert.Throws<ArgumentException>(() => ClientMessageWriter.Serialize(new RetrySearchMessage(Sid, "x_1")));
        Assert.Throws<ArgumentException>(() => ClientMessageWriter.Serialize(new RetrySearchMessage("bad id", "r_1")));
    }

    [Fact]
    public void Set_outputs_still_requires_one_output_even_with_auto_answer()
    {
        Assert.Throws<ArgumentException>(() => ClientMessageWriter.Serialize(new SetOutputsMessage(Sid, false, false, false, true)));
    }
}
