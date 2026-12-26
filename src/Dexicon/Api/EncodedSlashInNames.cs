namespace Dexicon.Api;

/// <summary>
/// Decodes <c>%2F</c> in the route values that carry a corpus or chunk set name. The server decodes every other
/// escape in a path and leaves that one, so a corpus named <c>team/docs</c> was looked up as <c>team%2Fdocs</c>
/// and not found. A new name cannot contain <c>%2F</c> (<see cref="CorpusConfiguration.NameProblem"/>), so it stands
/// for a slash; a corpus or set that was given such a name earlier is reached by id.
/// </summary>
internal static class EncodedSlashInNames
{
    private static readonly string[] Names = ["nameOrId", "setName"];

    public static Task InvokeAsync(HttpContext http, RequestDelegate next)
    {
        foreach (var key in Names)
            if (http.Request.RouteValues.TryGetValue(key, out var value) && value is string name)
                http.Request.RouteValues[key] = name.Replace("%2F", "/", StringComparison.OrdinalIgnoreCase);

        return next(http);
    }
}
