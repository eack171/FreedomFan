namespace FanPilot.Control;

/// <summary>
/// In-memory history, no database: 1-second samples for 10 minutes, 10-second averages for 24 hours.
/// </summary>
public sealed class History
{
    const int FineCap = 600, CoarseCap = 8640, CoarseEvery = 10;

    readonly object _lock = new();
    readonly Ring _fine = new(FineCap), _coarse = new(CoarseCap);
    readonly Dictionary<string, float> _acc = new();
    readonly Dictionary<string, int> _accN = new();
    int _accCount;

    public void Add(long unixSec, IReadOnlyDictionary<string, float?> values)
    {
        lock (_lock)
        {
            _fine.Add(unixSec, values);
            foreach (var (k, v) in values)
            {
                if (v is not float f) continue;
                _acc[k] = _acc.GetValueOrDefault(k) + f;
                _accN[k] = _accN.GetValueOrDefault(k) + 1;
            }
            if (++_accCount >= CoarseEvery)
            {
                var avg = _acc.ToDictionary(kv => kv.Key, kv => (float?)(kv.Value / _accN[kv.Key]));
                _coarse.Add(unixSec, avg);
                _acc.Clear(); _accN.Clear(); _accCount = 0;
            }
        }
    }

    /// <summary>Column-oriented data ready for uPlot: { t: [...], series: { id: [...] } }.</summary>
    public object Query(int rangeSec)
    {
        lock (_lock)
        {
            var src = rangeSec <= FineCap ? _fine : _coarse;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var rows = src.Items().Where(r => r.T >= now - rangeSec).ToList();
            var keys = rows.SelectMany(r => r.V.Keys).Distinct().ToList();
            return new
            {
                t = rows.Select(r => r.T).ToArray(),
                series = keys.ToDictionary(k => k, k => rows.Select(r => r.V.GetValueOrDefault(k)).ToArray())
            };
        }
    }

    sealed record Row(long T, Dictionary<string, float?> V);

    sealed class Ring(int cap)
    {
        readonly Row?[] _buf = new Row?[cap];
        int _head, _count;

        public void Add(long t, IReadOnlyDictionary<string, float?> v)
        {
            _buf[_head] = new Row(t, new Dictionary<string, float?>(v));
            _head = (_head + 1) % cap;
            if (_count < cap) _count++;
        }

        public IEnumerable<Row> Items()
        {
            int start = (_head - _count + cap) % cap;
            for (int i = 0; i < _count; i++) yield return _buf[(start + i) % cap]!;
        }
    }
}
