using RecurOpus.Commands;

namespace RecurOpus;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            var command = ConvertCommand.BuildCommand();
            return await command.Parse(args).InvokeAsync();
        }
        catch (Exception ex)
        {
            Log.Fatal($"Unhandled error\n{ex}");
            return 1;
        }
    }
}
