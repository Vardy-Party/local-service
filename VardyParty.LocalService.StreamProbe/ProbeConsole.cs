namespace VardyParty.LocalService.StreamProbe;

/// <summary>Redacting, flushing console: each line is visible the moment it is written.</summary>
public static class ProbeConsole
{
    private static readonly object Gate = new();

    public static void Line(string text)
    {
        lock (Gate)
        {
            Console.Out.WriteLine(Redactor.Redact(text));
            Console.Out.Flush();
        }
    }

    public static void Result(ProbeResult result) => Line(result.Format());
}
