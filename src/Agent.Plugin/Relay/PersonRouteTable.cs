using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Template;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// The routes of the harness a person may reach through the plugin's site, as the harness published them
/// at registration, ready to match a browser's request against.
/// </summary>
/// <remarks>
/// A browser addresses a route by its harness template without the person: <c>/people/{subject}/memories</c>
/// is <c>/memories</c> on the site. The person in the path the harness is called with is the subject the
/// plugin's sign-in verified, and no other: a request whose path carries a person of its own matches
/// nothing, because no browser template has a <c>{subject}</c> in it.
/// </remarks>
internal sealed class PersonRouteTable
{
    private const string PersonPrefix = "/people/{subject}";
    private const string SubjectParameter = "subject";

    public static readonly PersonRouteTable Empty = new([]);

    private readonly Entry[] _entries;

    private PersonRouteTable(Entry[] entries) => _entries = entries;

    /// <summary>The table of the routes a harness published; a route that cannot be relayed safely is left out.</summary>
    public static PersonRouteTable Of(IReadOnlyList<PersonRoute>? published)
    {
        var entries = new List<Entry>();
        foreach (var route in published ?? [])
            if (Entry.TryCreate(route) is { } entry)
                entries.Add(entry);

        // A segment of text is tried before a parameter in the same place, as a router does.
        return new PersonRouteTable([.. entries.OrderBy(e => e.Specificity, StringComparer.Ordinal)]);
    }

    /// <summary>How many routes the table relays.</summary>
    public int Count => _entries.Length;

    /// <summary>The route a request for <paramref name="path"/> (below the plugin's prefix) with <paramref name="method"/> is, or null.</summary>
    public PersonMatch? Find(string method, PathString path)
    {
        foreach (var entry in _entries)
        {
            if (!string.Equals(entry.Method, method, StringComparison.OrdinalIgnoreCase))
                continue;

            var values = new RouteValueDictionary();
            if (entry.Browser.TryMatch(path, values))
                return new PersonMatch(entry, values);
        }

        return null;
    }

    internal sealed class Entry
    {
        private Entry(string method, bool download, string? capability, TemplateMatcher browser, RouteTemplate harness)
        {
            Method = method;
            Download = download;
            Capability = capability;
            Browser = browser;
            Harness = harness;
        }

        public string Method { get; }

        public bool Download { get; }

        /// <summary>The capability a person must hold for the route, or null.</summary>
        public string? Capability { get; }

        /// <summary>Sorts a route with text in a place before one with a parameter there.</summary>
        public string Specificity => string.Join('/', Browser.Template.Segments.Select(
            segment => string.Concat(segment.Parts.Select(part => part.IsLiteral ? "0" + part.Text : "1"))));

        public TemplateMatcher Browser { get; }

        public RouteTemplate Harness { get; }

        public static Entry? TryCreate(PersonRoute route)
        {
            if (string.IsNullOrWhiteSpace(route.Method) || string.IsNullOrWhiteSpace(route.Template))
                return null;

            RouteTemplate harness;
            RouteTemplate browser;
            try
            {
                harness = TemplateParser.Parse(route.Template);
                var browserText = route.Template.StartsWith(PersonPrefix + "/", StringComparison.Ordinal)
                    ? route.Template[PersonPrefix.Length..]
                    : route.Template;
                browser = TemplateParser.Parse(browserText);
            }
            catch (ArgumentException)
            {
                return null;
            }

            // The person is named once, at the front. A route that names them anywhere else, or that takes a
            // catch-all or an optional segment, is not relayed: its path could not be built from the verified
            // subject and the request's own values alone.
            if (browser.Parameters.Any(p => p.IsCatchAll || p.IsOptional
                    || string.Equals(p.Name, SubjectParameter, StringComparison.OrdinalIgnoreCase))
                || harness.Parameters.Any(p => p.IsCatchAll || p.IsOptional))
                return null;

            return new Entry(
                route.Method.ToUpperInvariant(), route.Download, string.IsNullOrWhiteSpace(route.Capability) ? null : route.Capability, new TemplateMatcher(browser, new RouteValueDictionary()), harness);
        }
    }
}

/// <summary>A request that matched a route a person may reach.</summary>
internal sealed class PersonMatch(PersonRouteTable.Entry entry, RouteValueDictionary values)
{
    /// <summary>Whether the answer is a file.</summary>
    public bool Download => entry.Download;

    /// <summary>The capability a person must hold for the route; null when any signed-in person may reach it.</summary>
    public string? Capability => entry.Capability;

    /// <summary>
    /// The harness path for this request as <paramref name="subject"/>, the person the plugin verified;
    /// null when a segment of the request could not be put in a path as itself.
    /// </summary>
    public string? PathFor(string subject)
    {
        var path = new System.Text.StringBuilder();
        foreach (var segment in entry.Harness.Segments)
        {
            path.Append('/');
            foreach (var part in segment.Parts)
            {
                if (part.IsLiteral)
                {
                    path.Append(part.Text);
                    continue;
                }

                var value = string.Equals(part.Name, "subject", StringComparison.Ordinal)
                    ? subject
                    : values.TryGetValue(part.Name!, out var given) ? given?.ToString() : null;
                if (string.IsNullOrEmpty(value) || value is "." or "..")
                    return null;

                path.Append(Uri.EscapeDataString(value));
            }
        }

        return path.ToString();
    }
}
