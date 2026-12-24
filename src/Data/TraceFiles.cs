namespace Data;

/// <summary>
/// Where the worker keeps the trace and the screenshot of a failed job, and where the Api looks for
/// them. Built from ids only: an order number comes from the caller and could point outside the folder.
/// </summary>
public static class TraceFiles
{
    public static string Trace(string folder, Guid runId, Guid jobId) =>
        Path.Combine(folder, runId.ToString(), $"{jobId}.zip");

    public static string Screenshot(string tracePath) => Path.ChangeExtension(tracePath, ".png");
}
