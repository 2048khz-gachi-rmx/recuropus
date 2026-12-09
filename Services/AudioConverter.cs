using System.Diagnostics;
using RecurOpus.Models;

namespace RecurOpus.Services;

public static class AudioConverter
{
    const int AlbumArtSize = 640; // TODO: this should be a config

    /// <summary>
    /// Spawns ffmpeg for decoding, pipes its stdout to opusenc, and waits for completion.
    /// </summary>
    /// <returns>Success, plus the stderr of whichever stage complained. On success there is an opus file at OutputPath.</returns>
    public static async Task<(bool Success, string? Error)> Convert(ConversionParams convParams, Action<string>? logger = null)
    {
        // Encode to a temp file so a failed run can't leave a corrupt .opus at the final path
        var tempOutputPath = convParams.OutputPath + ".part";

        string[] ffmpegArgs =
        [
            "-hide_banner",
            "-loglevel", "error",
            "-i", convParams.InputPath,
            "-map_metadata", "0",
            "-metadata", "comment=",
            "-metadata", "purl=",
            "-metadata", "synopsis=",
            "-metadata", "description=",
            "-metadata", "encoder=",
            "-fps_mode", "passthrough",
            "-c:v", "mjpeg",
            "-vf", $"scale=-1:'min(iw,{AlbumArtSize})'",
            "-f", "flac",
            "-n",
            "pipe:1"
        ];

        // Build opusenc args: read FLAC from stdin -> encode to opus
        string[] opusencArgs =
        [
            "--music",
            "--framesize", "20",
            "--bitrate", convParams.Bitrate.ToString(),
            "--quiet",
            "-",
            tempOutputPath
        ];

        logger?.Invoke($"ffmpeg args: {string.Join(" ", ffmpegArgs)}");
        logger?.Invoke($"opusenc args: {string.Join(" ", opusencArgs)}");

        using var ffmpegProcess = new Process { StartInfo = CreateStartInfo(convParams.FfmpegPath, ffmpegArgs, pipeStdin: false) };
        using var opusencProcess = new Process { StartInfo = CreateStartInfo(convParams.OpusencPath, opusencArgs, pipeStdin: true) };

        try
        {
            ffmpegProcess.Start();
            opusencProcess.Start();

            // Drain stderr concurrently so a full pipe can't block either process
            var ffmpegErrorTask = ffmpegProcess.StandardError.ReadToEndAsync();
            var opusencErrorTask = opusencProcess.StandardError.ReadToEndAsync();

            // Pipe ffmpeg stdout -> opusenc stdin
            await ffmpegProcess.StandardOutput.BaseStream.CopyToAsync(opusencProcess.StandardInput.BaseStream);
            opusencProcess.StandardInput.Close();

            await Task.WhenAll(ffmpegErrorTask, opusencErrorTask,
                ffmpegProcess.WaitForExitAsync(), opusencProcess.WaitForExitAsync());

            var success = ffmpegProcess.ExitCode == 0 && opusencProcess.ExitCode == 0;

            if (success)
                File.Move(tempOutputPath, convParams.OutputPath, overwrite: true);
            else
                TryDelete(tempOutputPath);

            return (success, CombineErrors(await ffmpegErrorTask, await opusencErrorTask));
        }
        catch (Exception ex)
        {
            TryKillProcess(ffmpegProcess);
            TryKillProcess(opusencProcess);
            TryDelete(tempOutputPath);
            return (false, ex.Message);
        }
    }

    static ProcessStartInfo CreateStartInfo(string exe, string[] args, bool pipeStdin)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardInput = pipeStdin,
            RedirectStandardOutput = !pipeStdin,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);

        return startInfo;
    }

    static string? CombineErrors(string ffmpegError, string opusencError)
    {
        var combined = string.Join(Environment.NewLine,
            new[] { ffmpegError, opusencError }.Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e.Trim()));

        return combined.Length > 0 ? combined : null;
    }

    static void TryKillProcess(Process proc)
    {
        try
        {
            proc.Kill();
        }
        catch
        {
            // Already exited
        }
    }

    static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // Best effort; a stale .part file is harmless
        }
    }
}
