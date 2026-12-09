using RecurOpus.Models;
using Serilog;

namespace RecurOpus.Services;

public static class ConverterService
{
	/// <returns>The number of failures (0 = everything converted).</returns>
	public static async Task<int> Run(CommandConfig config)
	{
		if (config.MaxJobs < 1)
		{
			Log.Error("Max jobs must be at least 1, got {maxJobs}", config.MaxJobs);
			return 1;
		}

		if (GetWalkContext(config) is not { } ctx)
			return 1;

		var ffmpegPath = ResolveTool("ffmpeg");
		var opusencPath = ResolveTool("opusenc");

		if (!config.DryRun)
			Directory.CreateDirectory(ctx.OutputRoot);

		Log.Information("Converting from {input}", ctx.InputIsFile ? ctx.InputPath : ctx.InputRoot);
		Log.Information("Converting to {bitrate}kbps ({maxJobs} simultaneous jobs)", config.Bitrate, config.MaxJobs);
		Log.Information("Output will be placed in {outputRoot}", ctx.OutputRoot);

		// Phase 1: walk. Nothing is written here, so the tree being scanned doesn't change under us.
		var walk = ctx.InputIsFile ? QueueSingleFile(ctx) : RecurseDirectory(ctx.InputRoot, ctx);
		var failures = walk.Failures;

		// Flattening can map several inputs onto the same output; refuse instead of letting them race
		var collisions = walk.Conversions
			.GroupBy(job => job.Dest, StringComparer.OrdinalIgnoreCase)
			.Where(group => group.Count() > 1)
			.ToList();

		foreach (var collision in collisions)
		{
			Log.Error("Multiple inputs map to the same output: {dest} <- {sources}",
				collision.Key, string.Join(", ", collision.Select(job => job.Source)));
		}

		if (collisions.Count > 0)
			return failures + collisions.Count;

		// Phase 2: copy non-audio files, and only once those are done...
		if (walk.Copies.Count > 0)
		{
			Log.Information("Copying {count} file(s)...", walk.Copies.Count);
			failures += await RunConcurrent(walk.Copies, config.MaxJobs, CopyFile);
		}

		// Phase 3: ...start encoding, so a half-copied library never gets converted
		if (walk.Conversions.Count > 0)
		{
			var started = 0;
			Log.Information("Converting {count} file(s)...", walk.Conversions.Count);

			failures += await RunConcurrent(walk.Conversions, config.MaxJobs,
				job => ConvertFile(job, Interlocked.Increment(ref started), walk.Conversions.Count));
		}

		Log.Information("Done.");
		return failures;

		async Task<bool> ConvertFile((string Source, string Dest) job, int index, int total)
		{
			var relSource = Path.GetRelativePath(ctx.InputRoot, job.Source);
			var relDest = Path.GetRelativePath(ctx.OutputRoot, job.Dest);

			if (config.DryRun)
			{
				Log.Information("[DRY RUN] Encoding {relSource} -> {relDest}", relSource, relDest);
				return true;
			}

			Log.Information("{idx}/{total}: {relSource}", index, total, relSource);

			Directory.CreateDirectory(Path.GetDirectoryName(job.Dest)!);

			var convParams = new ConversionParams(
				ffmpegPath, opusencPath, job.Source, job.Dest, config.Bitrate);

			var (success, error) = await AudioConverter.Convert(convParams, Log.Debug);

			if (success)
			{
				Log.Debug("OK: {relDest}", relDest);
				return true;
			}

			Log.Error("Conversion failed: {relSource}: {error}", relSource, error ?? "unknown error");
			return false;
		}

		Task<bool> CopyFile((string Source, string Dest) job)
		{
			var relSource = Path.GetRelativePath(ctx.InputRoot, job.Source);

			if (config.DryRun)
			{
				Log.Information("[DRY RUN] Copy {relSource} -> {dest}", relSource, job.Dest);
				return Task.FromResult(true);
			}

			Directory.CreateDirectory(Path.GetDirectoryName(job.Dest)!);
			File.Copy(job.Source, job.Dest, true);
			Log.Debug("[COPY] {relSource}", relSource);
			return Task.FromResult(true);
		}
	}

	/// <summary>
	/// Works out what to read, where to write, and how (<paramref name="config"/> already has its regexes compiled).
	/// </summary>
	/// <returns>The walk context, or null when the input path doesn't exist.</returns>
	static WalkContext? GetWalkContext(CommandConfig config)
	{
		var inputPath = Path.GetFullPath(config.InputDir);
		var inputIsFile = File.Exists(inputPath);

		if (!inputIsFile && !Directory.Exists(inputPath))
		{
			Log.Error("Input path does not exist: {inputPath}", inputPath);
			return null;
		}

		// For a single file the input root is its parent directory, so relative paths still work
		var inputRoot = inputIsFile
			? (Path.GetDirectoryName(inputPath) ?? Path.GetPathRoot(inputPath) ?? ".")
				.TrimEnd('/', '\\') + Path.DirectorySeparatorChar
			: inputPath.TrimEnd('/', '\\') + Path.DirectorySeparatorChar;

		var outputRoot = !string.IsNullOrEmpty(config.OutputDir)
			? Path.IsPathRooted(config.OutputDir) ? config.OutputDir : Path.GetFullPath(config.OutputDir)
			: inputIsFile
				// Single file: drop the .opus into the current directory
				? Path.GetFullPath(".")
				// Directory: derive the output dir from the input root's resolved name
				: Path.GetFullPath($"./{Path.GetFileName(inputRoot.TrimEnd('/', '\\'))}");

		outputRoot = outputRoot.TrimEnd('/', '\\') + Path.DirectorySeparatorChar;

		// Output equal to the input is a valid in-place conversion; a nested output dir gets skipped by the walk
		return new WalkContext(inputPath, inputRoot, outputRoot, inputIsFile,
			IsSamePath(inputRoot, outputRoot), config, config.GetExtensions());
	}

	/// <summary>Prefers a copy next to the executable, then falls back to PATH.</summary>
	static string ResolveTool(string name)
	{
		var bundled = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? name + ".exe" : name);
		return File.Exists(bundled) ? bundled : name;
	}

	/// <summary>
	/// A single input file was given: queue it for conversion (no copying, no directory recursion).
	/// </summary>
	static Walk QueueSingleFile(WalkContext ctx)
	{
		var walk = new Walk();
		var fileName = Path.GetFileName(ctx.InputPath);
		var ext = Path.GetExtension(ctx.InputPath);

		if (ctx.Config.CompiledFileRegex?.IsMatch(fileName) == false)
			Log.Warning("Input file does not match the filename regex: {fileName}", fileName);
		else if (ctx.Config.CompiledFullRegex?.IsMatch(ctx.InputPath) == false)
			Log.Warning("Input file does not match the full path regex: {inputPath}", ctx.InputPath);
		else if (!ctx.ToConvert.Contains(ext))
			Log.Warning("Input file is not a convertible audio type ({ext}). Add it with -e if intended.", ext);
		else
		{
			walk.Conversions.Add((ctx.InputPath,
				Path.Combine(ctx.OutputRoot, GetOutputFileName(ctx.InputPath))));
			return walk;
		}

		walk.Failures++;
		return walk;
	}

	static string GetOutputFileName(string filePath)
	{
		const string prefix = "Topic - ";
		var name = Path.GetFileNameWithoutExtension(filePath);

		return (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? name[prefix.Length..] : name) + ".opus";
	}

	/// <summary>
	/// Whether both paths point at the same directory, ignoring a trailing separator and, on Windows, casing.
	/// Equality is used instead of a prefix check: the only directory that must not be walked is the output root
	/// itself, and everything inside it is unreachable once it is skipped.
	/// </summary>
	static bool IsSamePath(string first, string second) =>
		string.Equals(
			Path.TrimEndingDirectorySeparator(first),
			Path.TrimEndingDirectorySeparator(second),
			OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

	/// <summary>
	/// Recursively scan a directory, collecting every file the walk decides on. Writes nothing.
	/// </summary>
	static Walk RecurseDirectory(string dirPath, WalkContext ctx)
	{
		var walk = new Walk();

		if (!ctx.InPlace && IsSamePath(dirPath, ctx.OutputRoot))
			return walk;

		if (ctx.Config.CompiledDirRegex?.IsMatch(dirPath) == false)
		{
			Log.Debug("[DIR SKIP] {dirPath}", dirPath);
			return walk;
		}

		try
		{
			foreach (var entry in Directory.EnumerateFileSystemEntries(dirPath))
			{
				var attributes = File.GetAttributes(entry);

				if ((attributes & FileAttributes.Directory) == 0)
				{
					HandleFile(entry, ctx, walk);
					continue;
				}

				// Following junctions/symlinks can loop forever
				if ((attributes & FileAttributes.ReparsePoint) != 0)
				{
					Log.Debug("[SYMLINK SKIP] {entry}", entry);
					continue;
				}

				walk.Add(RecurseDirectory(entry, ctx));
			}
		}
		catch (UnauthorizedAccessException)
		{
			// Skip directories we don't have access to
		}
		catch (Exception ex)
		{
			Log.Error(ex, "Error thrown while traversing {dirPath}", dirPath);
			walk.Failures++;
		}

		return walk;
	}

	/// <summary>Check a single file's filters and add it to the walk as a conversion or a copy.</summary>
	static void HandleFile(string filePath, WalkContext ctx, Walk walk)
	{
		var fileName = Path.GetFileName(filePath);
		var ext = Path.GetExtension(filePath);

		if (ctx.Config.CompiledFileRegex?.IsMatch(fileName) == false)
		{
			Log.Debug("[FILE SKIP] {fileName}", fileName);
			return;
		}

		if (ctx.Config.CompiledFullRegex?.IsMatch(filePath) == false)
		{
			Log.Debug("[FULL SKIP] {filePath}", filePath);
			return;
		}

		var destPath = ctx.Config.Flatten
			? Path.Combine(ctx.OutputRoot, fileName)
			: Path.Combine(ctx.OutputRoot, Path.GetRelativePath(ctx.InputRoot, filePath));

		if (ctx.ToConvert.Contains(ext))
		{
			walk.Conversions.Add((filePath, Path.Combine(Path.GetDirectoryName(destPath)!, GetOutputFileName(filePath))));
			return;
		}

		// Converting in place: non-audio files are already where they belong
		if (ctx.Config.NoCopy || IsSamePath(destPath, filePath))
			return;

		walk.Copies.Add((filePath, destPath));
	}

	/// <summary>
	/// Runs <paramref name="job"/> over <paramref name="items"/> with bounded concurrency, logging anything that
	/// throws. A job reports failure by returning false.
	/// </summary>
	/// <returns>The number of failures.</returns>
	static async Task<int> RunConcurrent<T>(IEnumerable<T> items, int maxDegreeOfParallelism, Func<T, Task<bool>> job)
	{
		var failures = 0;

		await Parallel.ForEachAsync(items, new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism },
			async (item, _) =>
			{
				try
				{
					if (!await job(item))
						Interlocked.Increment(ref failures);
				}
				catch (Exception ex)
				{
					Log.Error(ex, "Job failed: {item}", item);
					Interlocked.Increment(ref failures);
				}
			});

		return failures;
	}

	/// <summary>What the walk found. Every directory merges its children's results into its own.</summary>
	sealed class Walk
	{
		public List<(string Source, string Dest)> Conversions { get; } = [];
		public List<(string Source, string Dest)> Copies { get; } = [];
		public int Failures { get; set; }

		public void Add(Walk child)
		{
			Conversions.AddRange(child.Conversions);
			Copies.AddRange(child.Copies);
			Failures += child.Failures;
		}
	}

	/// <summary>Everything the walk needs, so it doesn't have to be threaded through every call.</summary>
	readonly record struct WalkContext(
		string InputPath,
		string InputRoot,
		string OutputRoot,
		bool InputIsFile,
		bool InPlace,
		CommandConfig Config,
		HashSet<string> ToConvert);
}
