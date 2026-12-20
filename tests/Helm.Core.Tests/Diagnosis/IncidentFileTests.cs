using Helm.Core.Diagnosis;
using Helm.Core.Processes;

namespace Helm.Core.Tests.Diagnosis;

public sealed class IncidentFileTests
{
    private static Incident Sample(int i) => new(
        Guid.NewGuid(),
        new DateTimeOffset(2026, 10, 11, 14, 3, i % 60, TimeSpan.FromHours(2)),
        (IncidentKind)(i % 4),
        TimeSpan.FromMilliseconds(1234 + i),
        $"Explorer did not respond for 1.2 s ({i}).",
        ["Disk 4 active time rose to 100.0 % (normal 3.0 %).", "Ünïcødé ✓"],
        ["Stack and wait analysis needs tracing, which is not available in this version."],
        [new ProcessHistoryEntry("C:/chrome.exe", "chrome", 12.5, 1e9), new ProcessHistoryEntry("svc", "svc", double.NaN, double.NaN)]);

    [Fact]
    public void Incidents_round_trip_field_by_field()
    {
        Incident[] incidents = [Sample(1), Sample(2), Sample(3)];

        var back = IncidentFile.Decode(IncidentFile.Encode(incidents));

        Assert.Equal(incidents.Length, back.Count);
        for (var i = 0; i < incidents.Length; i++)
        {
            var (e, a) = (incidents[i], back[i]);
            Assert.Equal(e.Id, a.Id);
            Assert.Equal(e.Time, a.Time);
            Assert.Equal(e.Time.Offset, a.Time.Offset);
            Assert.Equal(e.Kind, a.Kind);
            Assert.Equal(e.Duration, a.Duration);
            Assert.Equal(e.Summary, a.Summary);
            Assert.Equal(e.Evidence, a.Evidence);
            Assert.Equal(e.Limitations, a.Limitations);
            Assert.Equal(e.TopProcesses, a.TopProcesses);
        }
    }

    [Fact]
    public void Encoding_drops_the_oldest_incidents_to_stay_under_the_cap()
    {
        var incidents = Enumerable.Range(0, 50).Select(Sample).ToArray();
        var one = IncidentFile.Encode([incidents[0]]).Length;

        var bytes = IncidentFile.Encode(incidents, maxBytes: one * 10);

        Assert.True(bytes.Length <= one * 10);
        var back = IncidentFile.Decode(bytes);
        Assert.InRange(back.Count, 8, 10);
        Assert.Equal(incidents[0].Id, back[0].Id);
    }

    [Fact]
    public void Clamp_limits_text_and_list_lengths()
    {
        var long_ = new string('x', 5000);
        var incident = Sample(0) with
        {
            Summary = long_,
            Evidence = [.. Enumerable.Repeat(long_, 40)],
            TopProcesses = [.. Enumerable.Range(0, 40).Select(static i => new ProcessHistoryEntry($"g{i}", "n", 1, 1))],
        };

        var clamped = IncidentFile.Clamp(incident);

        Assert.Equal(IncidentFile.MaxTextLength, clamped.Summary.Length);
        Assert.EndsWith("…", clamped.Summary, StringComparison.Ordinal);
        Assert.Equal(IncidentFile.MaxItems, clamped.Evidence.Count);
        Assert.Equal(IncidentFile.MaxItems, clamped.TopProcesses.Count);
        Assert.Single(IncidentFile.Decode(IncidentFile.Encode([clamped])));
    }

    [Fact]
    public void Lone_surrogates_and_a_clamp_inside_a_surrogate_pair_encode_and_round_trip()
    {
        // 398 characters, then an emoji (a surrogate pair) across the 400-character cut; a path with a lone surrogate.
        var incident = IncidentFile.Clamp(Sample(1) with
        {
            Summary = new string('a', 398) + "\U0001F600 and more",
            Evidence = ["window \uDC00 title"],
            TopProcesses = [new ProcessHistoryEntry("C:\\bad\uD800.exe", "bad\uD800", 1, 2)],
        });

        var back = Assert.Single(IncidentFile.Decode(IncidentFile.Encode([incident])));

        // What is kept in memory is exactly what survives a restart: no lone surrogates, no cut pair.
        Assert.Equal(incident.Summary, back.Summary);
        Assert.Equal(new string('a', 398) + "…", back.Summary);
        Assert.Equal("window \uFFFD title", back.Evidence[0]);
        Assert.Equal("C:\\bad\uFFFD.exe", back.TopProcesses[0].GroupKey);
        Assert.Equal(incident.TopProcesses, back.TopProcesses);
    }

    [Fact]
    public void Damaged_data_only_ever_throws_InvalidDataException()
    {
        var good = IncidentFile.Encode([Sample(1), Sample(2)]);
        var random = new Random(99);
        for (var i = 0; i < 3000; i++)
        {
            var data = (byte[])good.Clone();
            switch (i % 3)
            {
                case 0:
                    Array.Resize(ref data, random.Next(data.Length));
                    break;
                case 1:
                    for (var j = 0; j < 4; j++)
                    {
                        data[random.Next(12, data.Length)] ^= (byte)(1 << random.Next(8));
                    }

                    break;
                default:
                    random.NextBytes(data.AsSpan(12));
                    break;
            }

            try
            {
                IncidentFile.Decode(data);
            }
            catch (InvalidDataException)
            {
                // Expected for damaged data; anything else fails the test.
            }
        }

        Assert.Throws<InvalidDataException>(() => IncidentFile.Decode("NOTHELM!\u0001\0\0\0\0\0\0\0"u8.ToArray()));
        var future = (byte[])good.Clone();
        future[8] = 2;
        Assert.Contains("version 2", Assert.Throws<InvalidDataException>(() => IncidentFile.Decode(future)).Message,
            StringComparison.Ordinal);
    }
}
