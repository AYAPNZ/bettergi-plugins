using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>
/// 性能探测与 Debug 会话记录器：
/// 当 <c>DebugProbeMode == false</c> 时所有操作直接短路、零分配、零文件 IO；
/// 开启时记录单次传送的各阶段耗时、候选路线代价、缩放与拖动实测样本，写入 <c>probe_metrics.jsonl</c>。
/// </summary>
internal sealed class TeleportProbeSession
{
    private static readonly object FileLock = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly bool _enabled;
    private readonly string _pluginDataDirectory;
    private readonly ILogger _logger;
    private readonly Stopwatch _totalSw;
    private readonly ProbeRecord? _record;
    private long _actionEndTicks;

    public bool Enabled => _enabled;

    public TeleportProbeSession(
        bool enabled,
        string pluginDataDirectory,
        ILogger logger,
        string mapName,
        double targetX,
        double targetY,
        string? targetCountry,
        int retryAttempt)
    {
        _enabled = enabled;
        _pluginDataDirectory = pluginDataDirectory;
        _logger = logger;
        _totalSw = Stopwatch.StartNew();

        if (enabled)
        {
            _record = new ProbeRecord
            {
                TimestampUtc = DateTime.UtcNow,
                MapName = mapName,
                TargetX = Math.Round(targetX, 2),
                TargetY = Math.Round(targetY, 2),
                TargetCountry = targetCountry,
                RetryAttempt = retryAttempt,
            };
        }
    }

    public StageScope MeasureStage(string stageName, string? note = null)
    {
        return _enabled
            ? new StageScope(this, stageName, note, Stopwatch.StartNew())
            : default;
    }

    public void RecordStage(string stageName, double elapsedMs, string? note = null)
    {
        if (!_enabled || _record is null)
        {
            return;
        }

        _record.Stages.Add(new StageTiming
        {
            Stage = stageName,
            ElapsedMs = Math.Round(elapsedMs, 2),
            Note = note,
        });
    }

    public void SetPositionInfo(
        string source,
        Point2f initialPos,
        double initialZoom,
        bool miniMapUsedNavPrior,
        double? miniMapElapsedMs,
        double? navCacheAgeMs,
        bool edgeClampedVerify)
    {
        if (!_enabled || _record is null)
        {
            return;
        }

        _record.PositionSource = source;
        _record.InitialPos = ProbePoint.From(initialPos);
        _record.InitialZoom = Math.Round(initialZoom, 3);
        _record.MiniMapUsedNavPrior = miniMapUsedNavPrior;
        _record.MiniMapElapsedMs = miniMapElapsedMs is double m ? Math.Round(m, 2) : null;
        _record.NavCacheAgeMs = navCacheAgeMs is double a ? Math.Round(a, 1) : null;
        _record.EdgeClampedVerify = edgeClampedVerify;
    }

    public void SetPlanningInfo(PlannedRoute route)
    {
        if (!_enabled || _record is null)
        {
            return;
        }

        _record.ChosenStrategy = route.Chosen.Strategy.ToString();
        _record.ChosenEstimatedMs = Math.Round(route.Chosen.EstimatedMs, 1);
        _record.SwitchTargetArea = route.Chosen.SwitchAreaName;
        _record.CandidatePlans = route.Candidates
            .Select(c => new CandidatePlanSummary
            {
                Strategy = c.Strategy.ToString(),
                EstimatedMs = Math.Round(c.EstimatedMs, 1),
                DragSegments = c.DragSegments,
                ZoomCount = c.ZoomCount,
                SwitchArea = c.SwitchAreaName,
                Description = c.Description,
            })
            .ToList();
    }

    public void RecordZoom(string method, double fromZoom, double toZoom, double actualZoom, int notches, double elapsedMs)
    {
        if (!_enabled || _record is null)
        {
            return;
        }

        _record.ZoomSamples.Add(new ZoomSample
        {
            Method = method,
            FromZoom = Math.Round(fromZoom, 3),
            ToZoom = Math.Round(toZoom, 3),
            ActualZoom = Math.Round(actualZoom, 3),
            Error = Math.Round(actualZoom - toZoom, 3),
            Notches = notches,
            ElapsedMs = Math.Round(elapsedMs, 2),
        });
    }

    public void RecordDrag(
        int iteration,
        double intentPxX,
        double intentPxY,
        double expectedWorldDist,
        double actualWorldDist,
        double ratio,
        double cosine,
        bool zeroMoveDetected,
        int avoidedIconCount,
        int steps,
        double elapsedMs)
    {
        if (!_enabled || _record is null)
        {
            return;
        }

        double intentLen = Math.Sqrt(intentPxX * intentPxX + intentPxY * intentPxY);
        _record.DragSamples.Add(new DragSample
        {
            Iteration = iteration,
            IntentPxX = Math.Round(intentPxX, 1),
            IntentPxY = Math.Round(intentPxY, 1),
            IntentLenPx = Math.Round(intentLen, 1),
            ExpectedWorldDist = Math.Round(expectedWorldDist, 1),
            ActualWorldDist = Math.Round(actualWorldDist, 1),
            Ratio = Math.Round(ratio, 3),
            Cosine = Math.Round(cosine, 3),
            ZeroMoveDetected = zeroMoveDetected,
            AvoidedIconCount = avoidedIconCount,
            Steps = steps,
            ElapsedMs = Math.Round(elapsedMs, 2),
        });
    }

    public void RecordSwitchArea(
        string areaName,
        double zoomBefore,
        double zoomAfter,
        Point2f? expectedCenter,
        Point2f? actualCenter,
        double elapsedMs)
    {
        if (!_enabled || _record is null)
        {
            return;
        }

        _record.SwitchAreaSample = new SwitchAreaSample
        {
            AreaName = areaName,
            ZoomBefore = Math.Round(zoomBefore, 3),
            ZoomAfter = Math.Round(zoomAfter, 3),
            ExpectedCenter = expectedCenter is Point2f ec ? ProbePoint.From(ec) : null,
            ActualCenter = actualCenter is Point2f ac ? ProbePoint.From(ac) : null,
            ElapsedMs = Math.Round(elapsedMs, 2),
        };
    }

    public void MarkActionCompleted()
    {
        if (!_enabled)
        {
            return;
        }

        _actionEndTicks = _totalSw.ElapsedTicks;
    }

    public void CompleteAndFlush(bool success, string? failureReason = null)
    {
        if (!_enabled || _record is null)
        {
            return;
        }

        double totalMs = _totalSw.Elapsed.TotalMilliseconds;
        double actionMs = _actionEndTicks > 0
            ? _actionEndTicks * 1000.0 / Stopwatch.Frequency
            : totalMs;

        _record.Success = success;
        _record.FailureReason = failureReason;
        _record.TotalActionMs = Math.Round(actionMs, 2);
        _record.TotalElapsedMs = Math.Round(totalMs, 2);

        string zoomInfo = _record.ZoomSamples.Count == 0
            ? "0"
            : $"{_record.ZoomSamples.Count}({string.Join("+", _record.ZoomSamples.Select(z => z.Method))})";

        string miniMs = _record.MiniMapElapsedMs is double mm ? $"{mm:0}ms" : "-";
        _logger.LogInformation(
            "[GeminiProbe] map={Map} pos={Pos}({MiniMs}) plan={Plan}(est={Est:0}ms) zoom={Zoom} drag={Drag} switch={Switch} action={Action:0}ms total={Total:0}ms ok={Ok}",
            _record.MapName,
            _record.PositionSource ?? "Unknown",
            miniMs,
            _record.ChosenStrategy ?? "None",
            _record.ChosenEstimatedMs,
            zoomInfo,
            _record.DragSamples.Count,
            _record.SwitchAreaSample != null ? 1 : 0,
            _record.TotalActionMs,
            _record.TotalElapsedMs,
            success);

        if (string.IsNullOrWhiteSpace(_pluginDataDirectory))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(_pluginDataDirectory);
            string jsonLine = JsonSerializer.Serialize(_record, JsonOptions) + Environment.NewLine;
            string path = Path.Combine(_pluginDataDirectory, "probe_metrics.jsonl");
            lock (FileLock)
            {
                File.AppendAllText(path, jsonLine);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[GeminiProbe] 写入 probe_metrics.jsonl 失败");
        }
    }

    public readonly struct StageScope : IDisposable
    {
        private readonly TeleportProbeSession? _session;
        private readonly string? _stageName;
        private readonly string? _note;
        private readonly Stopwatch? _sw;

        internal StageScope(TeleportProbeSession session, string stageName, string? note, Stopwatch sw)
        {
            _session = session;
            _stageName = stageName;
            _note = note;
            _sw = sw;
        }

        public void Dispose()
        {
            if (_session != null && _stageName != null && _sw != null)
            {
                _sw.Stop();
                _session.RecordStage(_stageName, _sw.Elapsed.TotalMilliseconds, _note);
            }
        }
    }

    private sealed class ProbeRecord
    {
        public DateTime TimestampUtc { get; set; }
        public string MapName { get; set; } = string.Empty;
        public double TargetX { get; set; }
        public double TargetY { get; set; }
        public string? TargetCountry { get; set; }
        public int RetryAttempt { get; set; }
        public bool Success { get; set; }
        public string? FailureReason { get; set; }

        public string? PositionSource { get; set; }
        public ProbePoint? InitialPos { get; set; }
        public double InitialZoom { get; set; }
        public bool MiniMapUsedNavPrior { get; set; }
        public double? MiniMapElapsedMs { get; set; }
        public double? NavCacheAgeMs { get; set; }
        public bool EdgeClampedVerify { get; set; }

        public string? ChosenStrategy { get; set; }
        public double ChosenEstimatedMs { get; set; }
        public string? SwitchTargetArea { get; set; }
        public List<CandidatePlanSummary>? CandidatePlans { get; set; }

        public List<StageTiming> Stages { get; set; } = [];
        public List<ZoomSample> ZoomSamples { get; set; } = [];
        public List<DragSample> DragSamples { get; set; } = [];
        public SwitchAreaSample? SwitchAreaSample { get; set; }

        public double TotalActionMs { get; set; }
        public double TotalElapsedMs { get; set; }
    }

    private sealed class ProbePoint
    {
        public float X { get; set; }
        public float Y { get; set; }

        public static ProbePoint From(Point2f p) => new() { X = (float)Math.Round(p.X, 2), Y = (float)Math.Round(p.Y, 2) };
    }

    private sealed class StageTiming
    {
        public string Stage { get; set; } = string.Empty;
        public double ElapsedMs { get; set; }
        public string? Note { get; set; }
    }

    private sealed class CandidatePlanSummary
    {
        public string Strategy { get; set; } = string.Empty;
        public double EstimatedMs { get; set; }
        public int DragSegments { get; set; }
        public int ZoomCount { get; set; }
        public string? SwitchArea { get; set; }
        public string? Description { get; set; }
    }

    private sealed class ZoomSample
    {
        public string Method { get; set; } = string.Empty;
        public double FromZoom { get; set; }
        public double ToZoom { get; set; }
        public double ActualZoom { get; set; }
        public double Error { get; set; }
        public int Notches { get; set; }
        public double ElapsedMs { get; set; }
    }

    private sealed class DragSample
    {
        public int Iteration { get; set; }
        public double IntentPxX { get; set; }
        public double IntentPxY { get; set; }
        public double IntentLenPx { get; set; }
        public double ExpectedWorldDist { get; set; }
        public double ActualWorldDist { get; set; }
        public double Ratio { get; set; }
        public double Cosine { get; set; }
        public bool ZeroMoveDetected { get; set; }
        public int AvoidedIconCount { get; set; }
        public int Steps { get; set; }
        public double ElapsedMs { get; set; }
    }

    private sealed class SwitchAreaSample
    {
        public string AreaName { get; set; } = string.Empty;
        public double ZoomBefore { get; set; }
        public double ZoomAfter { get; set; }
        public ProbePoint? ExpectedCenter { get; set; }
        public ProbePoint? ActualCenter { get; set; }
        public double ElapsedMs { get; set; }
    }
}
