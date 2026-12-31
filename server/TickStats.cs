namespace SimServer;

/// <summary>
/// How long the ticks took: the simulation step and the sending of snapshots, summed up every five seconds
/// (--tick-stats, also on during a stress run). Used on the sim thread only.
/// </summary>
sealed class TickStats(ILogger log)
{
    private const double WindowMs = 5_000;
    private readonly List<double> _step = [];
    private readonly List<double> _send = [];
    private readonly List<double> _total = [];
    private double _windowStart;
    private TimeSpan _gcPause = GC.GetTotalPauseDuration();

    public void Add(double startMs, double steppedMs, double sentMs, double budgetMs, int ships, int clients)
    {
        if (_total.Count == 0)
            _windowStart = startMs;
        _step.Add(steppedMs - startMs);
        _send.Add(sentMs - steppedMs);
        _total.Add(sentMs - startMs);
        if (sentMs - _windowStart < WindowMs)
            return;
        int late = _total.Count(ms => ms > budgetMs);
        var pause = GC.GetTotalPauseDuration();
        Log.TickStats(
            log,
            _total.Count,
            Percentile(_step, 0.5),
            Percentile(_step, 0.99),
            Percentile(_send, 0.5),
            Percentile(_send, 0.99),
            Percentile(_total, 0.99),
            _total.Max(),
            late,
            (pause - _gcPause).TotalMilliseconds,
            ships,
            clients
        );
        _gcPause = pause;
        _step.Clear();
        _send.Clear();
        _total.Clear();

        static double Percentile(List<double> values, double part)
        {
            values.Sort();
            return values[Math.Min(values.Count - 1, (int)(values.Count * part))];
        }
    }
}
