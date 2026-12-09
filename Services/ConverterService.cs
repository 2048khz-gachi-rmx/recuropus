using RecurOpus.Models;
using Serilog;

namespace RecurOpus.Services;

public static class ConverterService
{
	/// <returns>The number of failures (0 = everything converted).</returns>
	public static async Task<int> Run(CommandConfig config)
	{
		// Resolve binary paths: bundled copy first, fall back to PATH
		var exeSuffix = OperatingSystem.IsWindows() ? ".exe" : "";
		var ffmpegPath = Path.Combine(AppContext.BaseDirectory, "ffmpeg" + exeSuffix);
		var opusencPath = Path.Combine(AppContext.BaseDirectory, "opusenc" + exeSuffix);
		if (!File.Exists(ffmpegPath)) ffmpegPath = "ffmpeg";
		if (!File.Exists(opusencPath)) opusencPath = "opusenc";

		// The input may be a directory (recursive scan) or a single file
		var inputPath = Path.GetFullPath(config.InputDir);
		var inputIsFile = File.Exists(inputPath);

		if (!inputIsFile && !Directory.Exists(inputPath))
		{
			Log.Error("Input path does not exist: {inputPath}", inputPath);
			return 1;
		}

		if (config.MaxJobs < 1)
		{
			Log.Error("Max jobs must be at least 1, got {maxJobs}", config.MaxJobs);
			return 1;
		}

		// For a single file, the input root is its parent directory so relative paths still work
		var inputRoot = inputIsFile
			? (Path.GetDirectoryName(inputPath) ?? Path.GetPathRoot(inputPath) ?? ".")
				.TrimEnd('/', '\\') + Path.DirectorySeparatorChar
			: inputPath.TrimEnd('/', '\\') + Path.DirectorySeparatorChar;

		string outputRoot;
		if (!string.IsNullOrEmpty(config.OutputDir))
		{
			outputRoot = Path.IsPathRooted(config.OutputDir)
				? config.OutputDir
				: Path.GetFullPath(config.OutputDir);
		}
		else if (inputIsFile)
		{
			// Single file: drop the .opus into the current directory
			outputRoot = Path.GetFullPath(".");
		}
		else
		{
			// Directory: derive the output dir from the input root's resolved name
			outputRoot = Path.GetFullPath($"./{Path.GetFileName(inputRoot.TrimEnd('/', '\\'))}");
		}

		outputRoot = outputRoot.TrimEnd('/', '\\') + Path.DirectorySeparatorChar;

		// Output equal to the input is a valid in-place conversion; only a nested output dir is skipped
		var inPlace = string.Equals(outputRoot, inputRoot, StringComparison.OrdinalIgnoreCase);

		// Create output directory if missing
		if (!config.DryRun && !Directory.Exists(outputRoot))
		{
			Directory.CreateDirectory(outputRoot);
		}

		Log.Information("Converting from {inputRoot}", inputIsFile ? inputPath : inputRoot);
		Log.Information("Converting to {bitrate}kbps ({maxJobs} simultaneous jobs)", config.Bitrate, config.MaxJobs);
		Log.Information("Output will be placed in {outputRoot}", outputRoot);

		var toConvert = config.GetExtensions();

		var convQueue = new List<(string Source, string Dest)>();

		var failures = inputIsFile
			? QueueSingleFile(inputPath, outputRoot, config, toConvert, convQueue)
			: RecurseDirectory(inputRoot, outputRoot, inputRoot, config, toConvert, convQueue, inPlace);

		// Flattening can map several inputs onto the same output; refuse instead of letting them race
		var collisions = convQueue
			.GroupBy(q => q.Dest, StringComparer.OrdinalIgnoreCase)
			.Where(g => g.Count() > 1)
			.ToList();

		foreach (var collision in collisions)
		{
			Log.Error("Multiple inputs map to the same output: {dest} <- {sources}",
				collision.Key, string.Join(", ", collision.Select(c => c.Source)));
		}

		if (collisions.Count > 0)
			return failures + collisions.Count;

		// Process the conversion queue with job limiting
		if (convQueue.Count > 0)
		{
			Log.Information("Converting {count} file(s)...", convQueue.Count);

			var semaphore = new SemaphoreSlim(config.MaxJobs, config.MaxJobs);
			var tasks = new List<Task>();

			for (var i = 0; i < convQueue.Count; i++)
			{
				var (source, dest) = convQueue[i];
				await semaphore.WaitAsync();
				var capturedIdx = i;

				var task = Task.Run(async () =>
				{
					try
					{
						var relSource = source.StartsWith(inputRoot, StringComparison.Ordinal)
							? source.Substring(inputRoot.Length)
							: source;
						var relDest = dest.StartsWith(outputRoot, StringComparison.Ordinal)
							? dest.Substring(outputRoot.Length)
							: dest;

						if (config.DryRun)
						{
							Log.Information("[DRY RUN] Encoding {relSource} -> {relDest}", relSource, relDest);
						}
						else
						{
							Log.Information("{idx}/{total}: {relSource}", capturedIdx + 1, convQueue.Count, relSource);

							// Ensure destination directory exists
							var destDir = Path.GetDirectoryName(dest)!;
							if (!Directory.Exists(destDir))
							{
								Directory.CreateDirectory(destDir);
							}

							var progress = new Progress<string>(Log.Debug);

							var convParams = new ConversionParams
							{
								FfmpegPath = ffmpegPath,
								OpusencPath = opusencPath,
								AlbumArtSize = 640, // TODO: this should be a config
								Bitrate = config.Bitrate,
								InputPath = source,
								OutputPath = dest
							};

							var (success, ffmpegErr, opusencErr) = await AudioConverter.Convert(convParams, progress);

							if (!success)
							{
								if (ffmpegErr != null) Log.Error("ffmpeg error: {error}", ffmpegErr.Trim());
								if (opusencErr != null) Log.Error("opusenc error: {error}", opusencErr.Trim());
								Interlocked.Increment(ref failures);
							}
							else
							{
								Log.Debug("OK: {relDest}", relDest);
							}
						}
					}
					catch (Exception ex)
					{
						Log.Error(ex, "Conversion failed: {source}", source);
						Interlocked.Increment(ref failures);
					}
					finally
					{
						semaphore.Release();
					}
				});

				tasks.Add(task);
			}

			await Task.WhenAll(tasks);
		}

		Log.Information("Done.");
		return failures;
	}

	/// <summary>
	/// A single input file was given: queue it for conversion (no copying, no directory recursion).
	/// </summary>
	/// <returns>1 when the file cannot be converted, otherwise 0.</returns>
	static int QueueSingleFile(string filePath, string outputRoot, CommandConfig config,
		HashSet<string> toConvert, List<(string Source, string Dest)> convQueue)
	{
		var fileName = Path.GetFileName(filePath);
		var ext = Path.GetExtension(filePath).ToLowerInvariant();

		if (config.CompiledFileRegex != null && !config.CompiledFileRegex.IsMatch(fileName))
		{
			Log.Warning("Input file does not match the filename regex: {fileName}", fileName);
			return 1;
		}

		if (config.CompiledFullRegex != null && !config.CompiledFullRegex.IsMatch(filePath))
		{
			Log.Warning("Input file does not match the full path regex: {filePath}", filePath);
			return 1;
		}

		if (!toConvert.Contains(ext))
		{
			Log.Warning("Input file is not a convertible audio type ({ext}). Add it with -e if intended.", ext);
			return 1;
		}

		convQueue.Add((filePath, Path.Combine(outputRoot, GetOutputFileName(filePath))));
		return 0;
	}

	static string GetOutputFileName(string filePath) =>
		Path.GetFileNameWithoutExtension(filePath).Replace("Topic - ", "") + ".opus";

	/// <summary>
	/// Recursively scan the input directory, building a conversion queue and copying non-audio files.
	/// </summary>
	/// <returns>The number of files that failed to copy.</returns>
	static int RecurseDirectory(string dirPath, string outputRoot, string inputRoot, CommandConfig config,
		HashSet<string> toConvert, List<(string Source, string Dest)> convQueue, bool inPlace)
	{
		if (!inPlace && dirPath.StartsWith(outputRoot, StringComparison.OrdinalIgnoreCase))
			return 0;

		if (config.CompiledDirRegex != null && !config.CompiledDirRegex.IsMatch(dirPath))
		{
			Log.Debug("[DIR SKIP] {dirPath}", dirPath);
			return 0;
		}

		var failures = 0;

		try
		{
			foreach (var entry in Directory.EnumerateFileSystemEntries(dirPath))
			{
				var attributes = File.GetAttributes(entry);

				if ((attributes & FileAttributes.Directory) != 0)
				{
					// Following junctions/symlinks can loop forever
					if ((attributes & FileAttributes.ReparsePoint) != 0)
					{
						Log.Debug("[SYMLINK SKIP] {entry}", entry);
						continue;
					}

					failures += RecurseDirectory(entry, outputRoot, inputRoot, config, toConvert, convQueue, inPlace);
				}
				else
				{
					failures += HandleFile(entry, outputRoot, inputRoot, config, toConvert, convQueue);
				}
			}
		}
		catch (UnauthorizedAccessException)
		{
			// Skip directories we don't have access to
		}
		catch (Exception ex)
		{
			Log.Error(ex, "Error thrown while traversing {dirPath}", dirPath);
			failures++;
		}

		return failures;
	}

	/// <summary>
	/// Handle a single file: check filters, determine if it should be converted or copied.
	/// </summary>
	/// <returns>1 when the copy failed, otherwise 0.</returns>
	static int HandleFile(string filePath, string outputRoot, string inputRoot, CommandConfig config,
		HashSet<string> toConvert, List<(string Source, string Dest)> convQueue)
	{
		var fileName = Path.GetFileName(filePath);
		var ext = Path.GetExtension(filePath).ToLowerInvariant();

		if (config.CompiledFileRegex != null && !config.CompiledFileRegex.IsMatch(fileName))
		{
			Log.Debug("[FILE SKIP] {fileName}", fileName);
			return 0;
		}

		if (config.CompiledFullRegex != null && !config.CompiledFullRegex.IsMatch(filePath))
		{
			Log.Debug("[FULL SKIP] {filePath}", filePath);
			return 0;
		}

		// Determine destination path
		string destPath;
		if (config.Flatten)
		{
			destPath = Path.Combine(outputRoot, fileName);
		}
		else
		{
			var relative = filePath.StartsWith(inputRoot, StringComparison.OrdinalIgnoreCase)
				? filePath.Substring(inputRoot.Length)
				: filePath;
			destPath = Path.Combine(outputRoot, relative);
		}

		if (toConvert.Contains(ext))
		{
			var finalDest = Path.Combine(Path.GetDirectoryName(destPath)!, GetOutputFileName(filePath));
			convQueue.Add((filePath, finalDest));
			return 0;
		}

		if (config.NoCopy)
			return 0;

		// Converting in place: non-audio files are already where they belong
		if (string.Equals(destPath, filePath, StringComparison.OrdinalIgnoreCase))
			return 0;

		if (config.DryRun)
		{
			Log.Information("[DRY RUN] Copy {fileName} -> {destPath}", fileName, destPath);
			return 0;
		}

		try
		{
			var destDir = Path.GetDirectoryName(destPath)!;
			if (!Directory.Exists(destDir))
				Directory.CreateDirectory(destDir);
			File.Copy(filePath, destPath, true);
			Log.Debug("[COPY] {fileName}", fileName);
			return 0;
		}
		catch (Exception ex)
		{
			Log.Error(ex, "Failed to copy {filePath}", filePath);
			return 1;
		}
	}
}
