using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Spruit.Spikes.Amqp.Memory;

// What a run is made with. Its fields are those of "start" in judge/records.json.
internal sealed record RunSettings(
    string Run,
    string Sitting,
    string Mode,
    string Library,
    int BodyBytes,
    int Partitions,
    bool Tls
);

// A place in the log: its number and its time are taken, and its fields follow.
internal sealed class Place(string name, long number, string utc, long mono)
{
    public string Name { get; } = name;

    public long Number { get; } = number;

    public string Utc { get; } = utc;

    public long Mono { get; } = mono;

    public Action<Utf8JsonWriter>? Fields { get; set; }

    public bool Complete { get; set; }
}

// The log of one run, as judge/records.py reads it: a start line, records numbered from 1, and a run
// line. A record's number and its time are taken together under one lock, so both only go up. What
// takes time to read, such as a delivery's sequence number, is added to a place that was taken before,
// and the lines are written in the order of the places. A record made after the run line is dropped: a
// library's callback may still come while it is closed.
internal sealed class RunLog(TextWriter output)
{
    private readonly JsonLines _output = new(output);
    private readonly Lock _lock = new();
    private readonly long _began = Stopwatch.GetTimestamp();
    private readonly Queue<Place> _places = new();
    private long _records;
    private bool _ended;

    public void Start(RunSettings s, Action<Utf8JsonWriter>? own = null) => _output.Write("start", w =>
        {
            w.WriteString("mode", s.Mode);
            w.WriteString("run", s.Run);
            w.WriteString("sitting", s.Sitting);
            w.WriteString("library", s.Library == "azure" ? "Microsoft.Azure.Amqp" : "AMQPNetLite.Core");
            w.WriteString("version", LibraryVersion(s.Library));
            w.WriteNumber("bodyBytes", s.BodyBytes);
            w.WriteNumber("partitions", s.Partitions);
            w.WriteString("runtime", RuntimeInformation.FrameworkDescription);
            w.WriteString("gc", Collector());
            w.WriteString("allocator", MallInfo2.Serves() ? "glibc" : "another");
            w.WriteString("allocatorVersion", Marshal.PtrToStringUTF8(GnuLibcVersion()));
            w.WriteString("tls", s.Tls ? TlsLibrary() : "none");
            w.WriteString("utc", Utc());
            own?.Invoke(w);
        });

    public void Record(string name, Action<Utf8JsonWriter>? fields = null) => Complete(Reserve(name), fields);

    public Place Reserve(string name)
    {
        lock (_lock)
        {
            long mono = (long)Stopwatch.GetElapsedTime(_began).TotalMicroseconds;
            var place = new Place(name, _records + 1, Utc(), mono);
            if (!_ended)
            {
                _records++;
                _places.Enqueue(place);
            }

            return place;
        }
    }

    public void Complete(Place place, Action<Utf8JsonWriter>? fields)
    {
        lock (_lock)
        {
            place.Fields = fields;
            place.Complete = true;
            while (!_ended && _places.TryPeek(out Place? next) && next.Complete)
            {
                _ = _places.Dequeue();
                _output.Write("evidence", w =>
                {
                    w.WriteString("event", next.Name);
                    w.WriteNumber("n", next.Number);
                    w.WriteString("utc", next.Utc);
                    w.WriteNumber("mono", next.Mono);
                    next.Fields?.Invoke(w);
                });
            }
        }
    }

    // Ends the log, and returns whether it holds the evidence. A run that could not do what it is for says
    // why; so does one with a record whose fields never came, which leaves out that record and all after it.
    public bool End(string? why)
    {
        lock (_lock)
        {
            _ended = true;
            why ??= _places.Count > 0 ? "a record was never completed" : null;
            _output.Write("run", w =>
            {
                w.WriteString("result", why is null ? "evidence recorded" : "inconclusive");
                w.WriteString("why", why);
                w.WriteNumber("evidenceRecords", _records - _places.Count);
                w.WriteNumber("evidenceDropped", _places.Count);
            });
            return why is null;
        }
    }

    // The package's version: the assembly's own says 2.7.0.0 for 2.7.5.
    internal static string LibraryVersion(string library)
    {
        System.Reflection.Assembly assembly =
            library == "azure"
                ? typeof(Microsoft.Azure.Amqp.AmqpConnection).Assembly
                : typeof(global::Amqp.Connection).Assembly;
        return FileVersionInfo.GetVersionInfo(assembly.Location).ProductVersion is { Length: > 0 } v
            ? v
            : throw new InvalidOperationException("the library has no version");
    }

    private static string TlsLibrary() =>
        "OpenSSL 0x" + SafeEvpPKeyHandle.OpenSslVersion.ToString("x8", CultureInfo.InvariantCulture);

    private static string Collector() =>
        (System.Runtime.GCSettings.IsServerGC ? "server" : "workstation")
        + (AppContext.TryGetSwitch("System.GC.Concurrent", out bool on) && !on ? ", not concurrent" : ", concurrent");

    private static string Utc() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

    [DllImport("libc", EntryPoint = "gnu_get_libc_version")]
    private static extern nint GnuLibcVersion();
}
