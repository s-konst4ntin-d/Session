using Session.Client.Core.Audio;

namespace Session.Client.Tests;

public class LevelMeterTests
{
    [Fact]
    public void Silence_GivesZeroLevelAndFloorDbfs()
    {
        var level = LevelMeter.Measure(new short[1600]);

        Assert.Equal(0.0, level.Rms);
        Assert.Equal(0.0, level.Peak);
        Assert.Equal(LevelMeter.FloorDbfs, level.RmsDbfs);
        Assert.Equal(LevelMeter.FloorDbfs, level.PeakDbfs);
    }

    [Fact]
    public void FullScaleSquareWave_IsZeroDbfs()
    {
        var samples = new short[1600];
        for (int i = 0; i < samples.Length; i++) samples[i] = i % 2 == 0 ? short.MaxValue : short.MinValue;

        var level = LevelMeter.Measure(samples);

        Assert.InRange(level.PeakDbfs, -0.01, 0.0);
        Assert.InRange(level.RmsDbfs, -0.01, 0.0);
    }

    [Fact]
    public void FullScaleSine_HasPeakZeroAndRmsMinus3Db()
    {
        var samples = new short[16000];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = (short)Math.Round(32767 * Math.Sin(2 * Math.PI * 1000 * i / 16000));

        var level = LevelMeter.Measure(samples);

        Assert.InRange(level.PeakDbfs, -0.01, 0.0);
        Assert.InRange(level.RmsDbfs, -3.07, -2.97);
    }

    [Fact]
    public void FloatInput_HalfScaleConstant_IsMinus6Db()
    {
        var level = LevelMeter.Measure(new float[] { 0.5f, -0.5f, 0.5f, -0.5f });

        Assert.InRange(level.RmsDbfs, -6.03, -6.01);
        Assert.InRange(level.PeakDbfs, -6.03, -6.01);
    }

    [Fact]
    public void EmptyInput_IsSilence()
    {
        Assert.Equal(LevelReading.Silence, LevelMeter.Measure(ReadOnlySpan<short>.Empty));
    }

    [Fact]
    public void Take_ReturnsAccumulatedLevelAndResets()
    {
        var meter = new LevelMeter();
        meter.Add(new short[] { 16384, -16384 });
        meter.Add(new short[] { 0, 0 });

        var first = meter.Take();
        Assert.Equal(0.5, first.Peak, 3);
        Assert.Equal(Math.Sqrt(0.25 / 2), first.Rms, 3);

        Assert.Equal(LevelReading.Silence, meter.Take());
    }

    [Theory]
    [InlineData(-60.0, 0)]
    [InlineData(-90.0, 0)]
    [InlineData(-30.0, 12)]
    [InlineData(0.0, 24)]
    [InlineData(10.0, 24)]
    public void LevelBar_FillsProportionally(double dbfs, int filled)
    {
        var bar = LevelBar.Render(dbfs, width: 24);

        Assert.Equal(24, bar.Length);
        Assert.Equal(filled, bar.Count(c => c == '#'));
    }
}
