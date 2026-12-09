using System.CommandLine;
using RecurOpus.Models;
using RecurOpus.Services;
using Serilog;
using Serilog.Events;

namespace RecurOpus.Commands;

public static class ConvertCommand
{
	private static readonly string ExampleBasePath = 
		OperatingSystem.IsWindows() ? @".\Music\Creed - Human Clay"
		: OperatingSystem.IsLinux() ? @"/home/larpmaster/Music/FIAB - I Am Sinistar"
		: OperatingSystem.IsMacOS() ? @"music/The Hotelier - It Never Goes Out"
		: OperatingSystem.IsFreeBSD() ? @"music/Agartha Is Calling"
		: /* wtf are you using */ @"music/The Space Warlord Organ Trading Simulator Official Companion Album";
	
	private static readonly string Description = $"""
		Recursively convert audio files to Opus format using ffmpeg and opusenc.

		Examples:
		  recuropus                            convert everything below the current directory
		  recuropus -i "music"                 convert a folder (like "{ExampleBasePath}")
		  recuropus -i "track.flac"            convert a single file (writes track.opus here)
		  recuropus -i music -o converted      explicit output folder
		  recuropus -i music -b 320 -j 8       320kbps, 8 jobs at a time
		  recuropus -i music -d                dry run, nothing is written
		  recuropus -i music -fr "^\d+ " -ip   only filenames matching a regex, case-insensitive
		  recuropus -i music -f -nc            flat output, convert only, copy nothing
		""";

	public static RootCommand BuildCommand()
	{
		var rootCommand = new RootCommand(Description);

		var bitrateOption = new Option<int>("--bitrate", "-b")
		{
			Description = "Target bitrate in kbps for Opus encoding.",
			DefaultValueFactory = _ => 160
		};

		var maxJobsOption = new Option<int>("--maxjobs", "-j")
		{
			Description = "Maximum number of simultaneous conversion jobs.",
			DefaultValueFactory = _ => Environment.ProcessorCount
		};

		var outDirOption = new Option<string>("--outdir", "-o", "--output")
		{
			Description = "Output directory for converted files.",
			DefaultValueFactory = _ => CommandConfig.DefaultOutputDir
		};

		var inDirOption = new Option<string>("--indir", "-i")
		{
			Description = "Input directory to recursively scan for audio files, or a single audio file to convert.",
			DefaultValueFactory = _ => Environment.CurrentDirectory
		};

		var fullRegexOption = new Option<string?>("--fullregex", "-p")
		{
			Description = "Regex pattern matched against the full file path. Overrides --fileregex and --dirregex if set."
		};

		var fileRegexOption = new Option<string?>("--fileregex", "-fr")
		{
			Description = "Regex pattern to filter filenames."
		};

		var dirRegexOption = new Option<string?>("--dirregex", "-dr")
		{
			Description = "Regex pattern matched against the full directory path."
		};

		var extensionsOption = new Option<string>("--extensions", "-e")
		{
			Description = "Comma-separated list of audio file extensions to convert.",
			DefaultValueFactory = _ => CommandConfig.DefaultExtensions
		};

		var dryRunOption = new Option<bool>("--dryrun", "-d")
		{
			Description = "Preview actions without performing any conversions or copies."
		};

		var flattenOption = new Option<bool>("--flatten", "-f")
		{
			Description = "Place all output files directly in the output root, ignoring directory structure."
		};

		var noCopyOption = new Option<bool>("--nocopy", "-nc", "--convertonly")
		{
			Description = "Skip copying non-audio files; only convert matching audio files."
		};

		var verboseOption = new Option<bool>("--verbose", "-v")
		{
			Description = "Enable verbose output."
		};

		var quietOption = new Option<bool>("--quiet", "-q")
		{
			Description = "Suppress non-error output."
		};

		var caseInsensitiveOption = new Option<bool>("--case-insensitive", "-ip")
		{
			Description = "Make regex pattern matching case-insensitive."
		};

		rootCommand.Options.Add(bitrateOption);
		rootCommand.Options.Add(maxJobsOption);
		rootCommand.Options.Add(outDirOption);
		rootCommand.Options.Add(inDirOption);
		rootCommand.Options.Add(fullRegexOption);
		rootCommand.Options.Add(fileRegexOption);
		rootCommand.Options.Add(dirRegexOption);
		rootCommand.Options.Add(extensionsOption);
		rootCommand.Options.Add(dryRunOption);
		rootCommand.Options.Add(flattenOption);
		rootCommand.Options.Add(noCopyOption);
		rootCommand.Options.Add(verboseOption);
		rootCommand.Options.Add(quietOption);
		rootCommand.Options.Add(caseInsensitiveOption);

		rootCommand.SetAction(async (parseResult, _) =>
		{
			var verbose = parseResult.GetValue(verboseOption);
			var quiet = parseResult.GetValue(quietOption);

			Program.LevelSwitch.MinimumLevel = verbose
				? LogEventLevel.Debug
				: quiet
					? LogEventLevel.Warning
					: LogEventLevel.Information;

			var config = new CommandConfig
			{
				Bitrate = parseResult.GetRequiredValue(bitrateOption),
				MaxJobs = parseResult.GetRequiredValue(maxJobsOption),
				OutputDir = parseResult.GetRequiredValue(outDirOption),
				InputDir = parseResult.GetRequiredValue(inDirOption),
				FullRegex = parseResult.GetValue(fullRegexOption),
				FileRegex = parseResult.GetValue(fileRegexOption),
				DirRegex = parseResult.GetValue(dirRegexOption),
				Extensions = parseResult.GetRequiredValue(extensionsOption),
				DryRun = parseResult.GetValue(dryRunOption),
				Flatten = parseResult.GetValue(flattenOption),
				NoCopy = parseResult.GetValue(noCopyOption),
				CaseInsensitive = parseResult.GetValue(caseInsensitiveOption)
			};

			try
			{
				config.CompileRegexes();
			}
			catch (ArgumentException ex)
			{
				Log.Error(ex, "Invalid regex pattern");
				return 1;
			}

			return await ConverterService.Run(config);
		});

		return rootCommand;
	}
}
