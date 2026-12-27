using System.Text.Json;
using Session.Client.Core.Assistant;
using Session.Client.Core.Protocol;

namespace Session.Client.Tests;

/// <summary>Задача 10: переключатели «Краткий текст» / «Подробности» / «Автоответ» и их хранение в settings.json.</summary>
public class OutputSettingsTests
{
    [Fact]
    public void Defaults_are_short_text_and_auto_answer_on_details_off()
    {
        var settings = new AppSettings();

        Assert.True(settings.ShortText);
        Assert.False(settings.Details);
        Assert.True(settings.AutoAnswer);
        Assert.Equal(new OutputSettings(true, false, true), settings.Outputs);
        Assert.Equal(OutputSettings.Default, settings.Outputs);
    }

    [Fact]
    public void Settings_file_of_stage_one_without_the_new_fields_gives_defaults()
    {
        using var dir = new TempDir();
        string path = dir.File("settings.json");
        File.WriteAllText(path, "{\"ServerAddress\":\"assistant.example.com\",\"CallProcessName\":\"Telegram\"}");

        var settings = new JsonSettingsStore(path).Load();

        Assert.Equal("assistant.example.com", settings.ServerAddress);
        Assert.Equal(OutputSettings.Default, settings.Outputs);
    }

    [Fact]
    public void Outputs_are_saved_to_settings_json_and_loaded_back()
    {
        using var dir = new TempDir();
        string path = dir.File("settings.json");
        var store = new JsonSettingsStore(path);

        store.Save(new AppSettings { ServerAddress = "x", ShortText = false, Details = true, AutoAnswer = false });

        var loaded = store.Load();
        Assert.Equal(new OutputSettings(false, true, false), loaded.Outputs);
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        Assert.False(json.RootElement.GetProperty("ShortText").GetBoolean());
        Assert.True(json.RootElement.GetProperty("Details").GetBoolean());
        Assert.False(json.RootElement.GetProperty("AutoAnswer").GetBoolean());
        Assert.False(json.RootElement.TryGetProperty("Outputs", out _));     // вычисляемое свойство в файл не пишется
    }

    [Fact]
    public void Hand_edited_file_with_both_text_outputs_off_still_gives_a_valid_combination()
    {
        using var dir = new TempDir();
        string path = dir.File("settings.json");
        File.WriteAllText(path, "{\"ShortText\":false,\"Details\":false,\"AutoAnswer\":false}");

        var outputs = new JsonSettingsStore(path).Load().Outputs;

        Assert.True(outputs.ShortText);
        Assert.False(outputs.Details);
        Assert.False(outputs.AutoAnswer);
    }

    [Fact]
    public void The_last_enabled_text_output_cannot_be_switched_off()
    {
        var shortOnly = new OutputSettings(true, false, true);
        var detailsOnly = new OutputSettings(false, true, true);

        Assert.Equal(shortOnly, shortOnly.WithShortText(false));
        Assert.Equal(detailsOnly, detailsOnly.WithDetails(false));
    }

    [Fact]
    public void Text_outputs_can_be_switched_when_the_other_one_stays_on()
    {
        var both = new OutputSettings(true, true, false);

        Assert.Equal(new OutputSettings(false, true, false), both.WithShortText(false));
        Assert.Equal(new OutputSettings(true, false, false), both.WithDetails(false));
        Assert.Equal(new OutputSettings(true, true, false), new OutputSettings(true, false, false).WithDetails(true));
        Assert.Equal(new OutputSettings(true, true, true), both with { AutoAnswer = true });
    }

    [Fact]
    public void Switching_details_on_first_then_short_text_off_gives_details_only()
    {
        var outputs = OutputSettings.Default.WithDetails(true).WithShortText(false);

        Assert.Equal(new OutputSettings(false, true, true), outputs);
    }

    [Fact]
    public void Normalize_enables_short_text_only_when_both_are_off()
    {
        Assert.Equal(new OutputSettings(true, false, true), new OutputSettings(false, false, true).Normalize());
        var detailsOnly = new OutputSettings(false, true, false);
        Assert.Same(detailsOnly, detailsOnly.Normalize());
    }
}

public class SourceLinkPolicyTests
{
    [Theory]
    [InlineData("https://example.com/")]
    [InlineData("http://example.com/path?q=1#frag")]
    [InlineData("https://sub.example.com:8443/a/b")]
    [InlineData("HTTPS://EXAMPLE.COM/")]
    public void Absolute_http_and_https_addresses_are_allowed(string url)
    {
        Assert.True(SourceLinkPolicy.TryParse(url, out var uri));
        Assert.NotNull(uri);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("ftp://example.com/file")]
    [InlineData("mailto:a@example.com")]
    [InlineData("ms-settings:")]
    [InlineData("//example.com/path")]
    [InlineData("/relative/path")]
    [InlineData("example.com")]
    [InlineData("https://user:secret@example.com/")]
    [InlineData("https://")]
    public void Everything_else_is_refused(string? url)
    {
        Assert.False(SourceLinkPolicy.TryParse(url, out _));
    }

    [Fact]
    public void Overlong_address_is_refused()
    {
        Assert.False(SourceLinkPolicy.TryParse("https://example.com/" + new string('a', 2100), out _));
    }
}

public class DetailsFormatterTests
{
    [Fact]
    public void Plain_text_is_a_single_segment()
    {
        var segments = DetailsFormatter.Parse("Просто текст без ссылок.");

        var segment = Assert.Single(segments);
        Assert.Equal("Просто текст без ссылок.", segment.Text);
        Assert.Null(segment.Link);
    }

    [Fact]
    public void Markdown_link_becomes_a_link_segment_between_text_segments()
    {
        var segments = DetailsFormatter.Parse("До [Документация](https://example.com/doc) после.");

        Assert.Equal(["До ", "Документация", " после."], segments.Select(s => s.Text).ToArray());
        Assert.Equal([false, true, false], segments.Select(s => s.Link is not null).ToArray());
        Assert.Equal("https://example.com/doc", segments[1].Link!.ToString());
    }

    [Fact]
    public void Several_links_and_leading_link_are_parsed()
    {
        var segments = DetailsFormatter.Parse("[Один](https://a.example/) и [Два](http://b.example/x).");

        Assert.Equal(["Один", " и ", "Два", "."], segments.Select(s => s.Text).ToArray());
        Assert.Equal([true, false, true, false], segments.Select(s => s.Link is not null).ToArray());
    }

    [Theory]
    [InlineData("[Клик](javascript:alert(1))")]
    [InlineData("[Файл](file:///C:/x)")]
    [InlineData("[Свой]( https://example.com/ )")]
    public void Unsafe_or_malformed_links_stay_plain_text(string text)
    {
        var segments = DetailsFormatter.Parse(text);

        Assert.All(segments, s => Assert.Null(s.Link));
        Assert.Equal(text, string.Concat(segments.Select(s => s.Text)));
    }

    [Fact]
    public void Link_that_is_still_streaming_stays_text_until_complete()
    {
        var partial = DetailsFormatter.Parse("См. [Доки](https://example.com/do");
        var complete = DetailsFormatter.Parse("См. [Доки](https://example.com/doc)");

        Assert.All(partial, s => Assert.Null(s.Link));
        Assert.Contains(complete, s => s.Link is not null);
    }

    [Fact]
    public void Empty_or_null_text_gives_no_segments()
    {
        Assert.Empty(DetailsFormatter.Parse(null));
        Assert.Empty(DetailsFormatter.Parse(""));
    }

    [Fact]
    public void Text_outside_links_is_preserved_byte_for_byte()
    {
        const string text = "Строка 1\n  - пункт [A](https://e.com/a)\n  - пункт 2";

        var segments = DetailsFormatter.Parse(text);

        Assert.Equal("Строка 1\n  - пункт A\n  - пункт 2", string.Concat(segments.Select(s => s.Text)));
    }
}
