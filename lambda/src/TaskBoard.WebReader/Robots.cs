namespace TaskBoard.WebReader;

/// <summary>
/// robots.txt reduced to Disallow prefixes for the group that names our user agent, else the <c>*</c> group.
/// Allow lines, wildcards, crawl-delay and sitemaps are ignored on purpose.
/// </summary>
public sealed class Robots(IReadOnlyList<string> disallow)
{
    public const string Agent = "aiboard-research";

    public static Robots AllowAll { get; } = new([]);

    public bool Allows(string pathAndQuery)
    {
        foreach (var d in disallow)
            if (pathAndQuery.StartsWith(d, StringComparison.Ordinal)) return false;
        return true;
    }

    public static Robots Parse(string text)
    {
        var named = new List<string>();
        var star = new List<string>();
        var hasNamed = false;
        var groupAgents = new List<string>();
        var inRules = false;

        foreach (var raw in text.Split('\n'))
        {
            var line = raw;
            var hash = line.IndexOf('#');
            if (hash >= 0) line = line[..hash];
            line = line.Trim();
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim().ToLowerInvariant();
            var value = line[(colon + 1)..].Trim();

            if (key == "user-agent")
            {
                if (inRules) { groupAgents.Clear(); inRules = false; }
                groupAgents.Add(value.ToLowerInvariant());
                if (value.Equals(Agent, StringComparison.OrdinalIgnoreCase)) hasNamed = true;
            }
            else if (key == "disallow")
            {
                inRules = true;
                if (value.Length == 0) continue;
                if (groupAgents.Contains(Agent)) named.Add(value);
                if (groupAgents.Contains("*")) star.Add(value);
            }
            else if (key == "allow")
            {
                inRules = true;
            }
        }
        return new Robots(hasNamed ? named : star);
    }
}
