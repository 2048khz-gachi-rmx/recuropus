namespace RecurOpus;

public enum LogLevel { Debug = 0, Info = 1, Warn = 2 }

public static class Log
{
	public static LogLevel MinimumLevel = LogLevel.Info;

	public static void Debug(string msg) { if (MinimumLevel <= LogLevel.Debug) Console.Out.WriteLine(msg); }
	public static void Info(string msg) { if (MinimumLevel <= LogLevel.Info) Console.Out.WriteLine(msg); }
	public static void Warn(string msg) { if (MinimumLevel <= LogLevel.Warn) Console.Out.WriteLine(msg); }
	public static void Error(string msg) => Console.Error.WriteLine(msg);
	public static void Fatal(string msg) => Console.Error.WriteLine(msg);
}
