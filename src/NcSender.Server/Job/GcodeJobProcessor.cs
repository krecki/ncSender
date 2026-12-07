using System.Diagnostics;
using NcSender.Core.Interfaces;
using NcSender.Core.Models;
using NcSender.Core.Utils;
using NcSender.Server.Infrastructure;
using NcSender.Server.Connection;

namespace NcSender.Server.Job;

internal class GcodeJobProcessor
{
    private readonly ICncController _controller;
    private readonly ICommandProcessor _commandProcessor;
    private readonly IServerContext _context;
    private readonly ILogger _logger;
    private readonly int _startLine;
    private readonly string[]? _resumeSequence;

    private volatile bool _isPaused;
    private volatile bool _isStopped;
    private readonly Stopwatch _stopwatch = new();

    public GcodeJobProcessor(
        ICncController controller,
        ICommandProcessor commandProcessor,
        IServerContext context,
        ILogger logger,
        int startLine = 1,
        string[]? resumeSequence = null)
    {
        _controller = controller;
        _commandProcessor = commandProcessor;
        _context = context;
        _logger = logger;
        _startLine = startLine;
        _resumeSequence = resumeSequence;
    }

    public void Pause() => _isPaused = true;
    public void Resume() => _isPaused = false;
    /// <summary>Why the controller rejected a line, if it did.</summary>
    public string? FailureReason { get; private set; }

    public void Stop() => _isStopped = true;

    // A job line is never optional. The command processor's hold guard exists
    // for commands a person typed -- dropping one of those is a courtesy --
    // but a job line that is dropped punches a hole in the middle of the
    // program. And the guard reads the LAST STATUS REPORT, so it still says
    // Hold for tens of milliseconds after the machine has already resumed:
    // an M0 in a tool-change event silently ate the next ten lines of a real
    // customer's job, taking the positioning moves and the F word with them,
    // so the run carried on into an arc it had no start point for, at
    // whatever feed the tool-change macro happened to leave behind.
    //
    // So the stream waits for a hold to clear instead of feeding lines into
    // it. This also covers the cases the processor's own _isPaused flag never
    // sees: an M0 in the g-code itself, or a feed hold from a pendant.
    private async Task WaitWhileHeldAsync()
    {
        while (!_isStopped && (
                   _context.State.MachineState.Status.StartsWith("Hold", StringComparison.OrdinalIgnoreCase)
                   || _context.State.MachineState.IsGrblHalToolChange))
        {
            await Task.Delay(50);
        }
    }


    public async Task ProcessLinesAsync()
    {
        var cachePath = Path.Combine(PathUtils.GetGcodeCacheDir(), "current.gcode");
        if (!File.Exists(cachePath))
        {
            _logger.LogError("No cached G-code file found at {Path}", cachePath);
            return;
        }

        var job = _context.State.JobLoaded;
        if (job is null) return;

        var totalLines = job.TotalLines;
        _stopwatch.Start();

        // Send resume preamble commands before processing the file
        // Route through command processor so M6 tool changes, plugin expansion,
        // safety checks, and IsToolChanging flow all work correctly
        if (_resumeSequence is { Length: > 0 })
        {
            _logger.LogInformation("Sending {Count} resume preamble commands", _resumeSequence.Length);
            foreach (var cmd in _resumeSequence)
            {
                if (_isStopped) break;

                var trimmed = cmd.Trim();
                if (string.IsNullOrEmpty(trimmed)) continue;

                // Wait while paused
                while (_isPaused && !_isStopped)
                {
                    await Task.Delay(100);
                }
                await WaitWhileHeldAsync();
                if (_isStopped) break;

                var processorContext = new CommandProcessorContext
                {
                    MachineState = _context.State.MachineState,
                    LineNumber = 0,
                    Filename = job.Filename,
                    Meta = new CommandMeta { SourceId = "resume" }
                };

                var result = await _commandProcessor.ProcessAsync(trimmed, processorContext);
                var stopsAfterSending = result.Refused && result.ShouldContinue;

                if (result.Error is { } refused && !stopsAfterSending)
                {
                    // A plugin failed on this line: running on without it is unsafe.
                    FailureReason = refused;
                    _isStopped = true;
                    break;
                }
                if (!result.ShouldContinue)
                    continue;

                foreach (var processedCmd in result.Commands)
                {
                    if (_isStopped) break;

                    var options = new CommandOptions
                    {
                        DisplayCommand = processedCmd.DisplayCommand ?? trimmed,
                        Meta = processedCmd.Meta ?? new CommandMeta { SourceId = "resume" }
                    };

                    await _controller.SendCommandAsync(processedCmd.Command, options);
                }

                if (stopsAfterSending && !_isStopped)
                {
                    FailureReason = result.Error ?? result.SkipReason ?? "a resume line was refused";
                    _isStopped = true;
                    break;
                }
            }
        }

        var fileLineNumber = 0;
        var bufferedSends = new Queue<Task<CommandResult>>();

        async Task<CommandResult?> WaitForBufferedSendAsync()
        {
            if (bufferedSends.Count == 0) return null;
            try
            {
                var result = await bufferedSends.Dequeue();
                return result.Status == "success" ? null : result;
            }
            catch (Exception ex)
            {
                return new CommandResult { Status = "error", ErrorMessage = ex.Message };
            }
        }

        async Task<bool> DrainBufferedSendsAsync()
        {
            CommandResult? firstFailure = null;
            while (bufferedSends.Count > 0)
            {
                var result = await WaitForBufferedSendAsync();
                if (result is not null && firstFailure is null) firstFailure = result;
            }
            if (firstFailure is null) return true;

            FailureReason = string.IsNullOrWhiteSpace(firstFailure.ErrorMessage)
                ? "The controller rejected a buffered G-code command"
                : firstFailure.ErrorMessage;
            _isStopped = true;
            _logger.LogWarning("Stopping job after buffered command failure: {Error}", FailureReason);
            return false;
        }

        using var reader = new StreamReader(cachePath);
        string? line;

        while ((line = await reader.ReadLineAsync()) is not null)
        {
            if (_isStopped) break;

            fileLineNumber++;

            // Skip lines before startLine (matching V1 behavior)
            if (fileLineNumber < _startLine)
            {
                continue;
            }

            // Wait while paused
            while (_isPaused && !_isStopped)
            {
                await Task.Delay(100);
            }
            await WaitWhileHeldAsync();

            if (_isStopped) break;

            // Skip blank lines
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                UpdateProgress(job, fileLineNumber, totalLines);
                continue;
            }

            // Strip existing N-numbers, prepend new one using original file line number
            var stripped = GcodePatterns.StripNNumber(trimmed);
            var numbered = $"N{fileLineNumber} {stripped}";

            // Detect M6 — set NextXYPosition to suppress return-to-position during job execution
            // (return-to-position is only for manual M6 invocations, not during program run)
            var m6Parse = GcodePatterns.ParseM6Command(stripped);
            XyPosition? nextXY = null;
            if (m6Parse.Matched && m6Parse.ToolNumber is not null)
                nextXY = new XyPosition { X = 0, Y = 0 };

            // A non-motion block is a synchronization barrier: all previously
            // buffered motion must be acknowledged before macros, tool changes,
            // modal changes or other stateful commands are processed.
            var rawLineCanBuffer = _controller.BufferedStreamingEnabled
                && BufferedStreamingPolicy.IsEligibleJobLine(stripped);
            if (!rawLineCanBuffer && !await DrainBufferedSendsAsync())
                break;

            // Process through command processor
            var processorContext = new CommandProcessorContext
            {
                MachineState = _context.State.MachineState,
                LineNumber = fileLineNumber,
                Filename = job.Filename,
                NextXYPosition = nextXY,
                Meta = new CommandMeta { SourceId = "job" }
            };

            var result = await _commandProcessor.ProcessAsync(numbered, processorContext);
            // A macro that stopped at a refused line comes back with the lines
            // before it. They run like earlier lines of the file, then the job stops.
            var stopsAfterSending = result.Refused && result.ShouldContinue;

            if (result.Error is { } refused && !stopsAfterSending)
            {
                // A plugin failed on this line: running on without it is unsafe.
                FailureReason = refused;
                _isStopped = true;
                break;
            }
            if (!result.ShouldContinue)
            {
                UpdateProgress(job, fileLineNumber, totalLines);
                continue;
            }

            // Only a pure motion line can join the Bluetooth pipeline. Anything
            // expanded into a macro or stateful command first drains the pipeline,
            // then follows the original send-and-wait path.
            var canBufferCommands = rawLineCanBuffer
                && result.Commands.Count > 0
                && result.Commands.All(c => BufferedStreamingPolicy.IsEligibleJobLine(c.Command));

            if (!canBufferCommands && !await DrainBufferedSendsAsync())
                break;

            foreach (var cmd in result.Commands)
            {
                if (_isStopped) break;

                // V1 parity: show original clean line (without N-prefix) for original commands,
                // use explicit displayCommand or cmd.command for plugin-expanded commands
                var displayCmd = cmd.DisplayCommand ?? (cmd.IsOriginal ? stripped : cmd.Command);

                var options = new CommandOptions
                {
                    DisplayCommand = displayCmd,
                    Meta = cmd.Meta ?? new CommandMeta { SourceId = "job" }
                };

                if (canBufferCommands)
                {
                    bufferedSends.Enqueue(_controller.SendCommandAsync(cmd.Command, options));
                    // Bound the number of outstanding tasks even when the
                    // controller's receive buffer is larger than expected.
                    if (bufferedSends.Count >= 64)
                    {
                        var bufferedResult = await WaitForBufferedSendAsync();
                        if (bufferedResult is not null)
                        {
                            FailureReason = string.IsNullOrWhiteSpace(bufferedResult.ErrorMessage)
                                ? $"Controller rejected line {fileLineNumber}"
                                : $"Line {fileLineNumber}: {bufferedResult.ErrorMessage}";
                            _isStopped = true;
                            break;
                        }
                    }
                }
                else
                {
                    var cmdResult = await _controller.SendCommandAsync(cmd.Command, options);
                    if (cmdResult.Status == "error")
                    {
                        _logger.LogWarning("Command error at line {Line}: {Error}", fileLineNumber, cmdResult.ErrorMessage);
                        FailureReason = string.IsNullOrWhiteSpace(cmdResult.ErrorMessage)
                            ? $"Controller rejected line {fileLineNumber}"
                            : $"Line {fileLineNumber}: {cmdResult.ErrorMessage}";
                        _isStopped = true;
                        break;
                    }
                }
            }

            if (stopsAfterSending && !_isStopped)
            {
                FailureReason = result.Error ?? $"Line {fileLineNumber}: {result.SkipReason ?? "a macro line was refused"}";
                _isStopped = true;
            }

            UpdateProgress(job, fileLineNumber, totalLines);
            if (_isStopped) break;
        }

        if (!_isStopped)
            await DrainBufferedSendsAsync();

        _stopwatch.Stop();
    }

    private void UpdateProgress(JobInfo job, int sentLine, int totalLines)
    {
        job.SentLine = sentLine;
        // Use GRBL's Ln field (actual executing line) when available,
        // falling back to sent line number (matches V1 getExecutingLine behavior)
        var machineLn = _context.State.MachineState.Ln;
        var executingLine = (machineLn > 0 && machineLn <= sentLine) ? machineLn : sentLine;

        job.CurrentLine = executingLine;

        if (totalLines > 0)
            job.ProgressPercent = Math.Round((double)executingLine / totalLines * 100, 2);

        var elapsedSec = _stopwatch.Elapsed.TotalSeconds;
        var pausedSec = job.JobPausedTotalSec;
        job.RuntimeSec = Math.Round(elapsedSec - pausedSec, 2);
        job.ActualElapsedSec = Math.Round(elapsedSec, 2);

        // V1 behavior: Remaining is a straight countdown from the load-time
        // estimate — EstimatedSec minus non-paused RuntimeSec. It never jumps
        // around because we do NOT recompute a per-line rate at runtime, and
        // it is allowed to go negative once the actual run overshoots the
        // estimate (the client renders "+HH:MM:SS" for negative values).
        // Recomputing from `RuntimeSec / executingLine * (totalLines - line)`
        // (the previous V2 formula) makes it swing every time a fast/slow
        // block runs. Only the estimated total, not the pace, drives Remaining.
        if (job.EstimatedSec.HasValue)
        {
            job.RemainingSec = Math.Round(job.EstimatedSec.Value - job.RuntimeSec, 2);
        }

        // No explicit broadcast here — CncEventBridge broadcasts state delta on every
        // status report (~100ms), which picks up these job field changes automatically.
        // Broadcasting full state here would compete with the delta tracker and cause
        // the client to see ahead-of-execution currentLine values.
    }
}
