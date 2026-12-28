namespace PPDS.Cli.Services.WebApi;

public static class WebApiWriteGuard
{
    public static bool IsMutating(HttpMethod method)
        => method != HttpMethod.Get && method != HttpMethod.Head && method != HttpMethod.Options;
}
