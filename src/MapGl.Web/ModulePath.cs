namespace MapGl.Web;

/// <summary>
/// Where the browser should look for this library's JavaScript.
///
/// <c>JSHost.ImportAsync</c> resolves a relative URL against <c>_framework/</c>, not against the
/// page, so "./_content/..." becomes "/_framework/_content/..." and 404s. Going up one level
/// lands on the application base wherever that is — the site root, or /maps/ when an ASP.NET app
/// mounts it under a path — which is what makes the control embeddable.
/// </summary>
internal static class ModulePath
{
    internal static string Of(string file) => "../_content/MapGl.Web/" + file;
}
