using System.Text.RegularExpressions;
using Shouldly;

namespace Clarity.Web.Tests;

public class FluentConventionTests
{
    private static readonly string WebRoot = Path.Combine(FindRepository(), "src", "Clarity.Web");

    [Fact]
    public void Controls_use_Fluent_components_except_progressive_HTTP_forms()
    {
        foreach (var path in Directory.EnumerateFiles(Path.Combine(WebRoot, "Components"), "*.razor", SearchOption.AllDirectories))
        {
            var markup = File.ReadAllText(path);
            var name = Path.GetFileName(path);
            Regex.IsMatch(markup, @"<(button|table)\b", RegexOptions.IgnoreCase).ShouldBeFalse(path);
            if (name is not "MainLayout.razor" and not "PersonaPicker.razor")
            {
                Regex.IsMatch(markup, @"<form\b", RegexOptions.IgnoreCase).ShouldBeFalse(path);
            }
            foreach (Match input in Regex.Matches(markup, @"<input\b[^>]*>", RegexOptions.IgnoreCase))
            {
                (name == "PersonaPicker.razor" && input.Value.Contains("type=\"hidden\"", StringComparison.Ordinal)).ShouldBeTrue(path);
            }
            markup.Contains('\u2014').ShouldBeFalse(path);
        }
    }

    [Fact]
    public void Adjacent_sibling_components_do_not_share_a_key()
    {
        // Blazor terminates the circuit when sibling keys collide during a re-render diff.
        foreach (var path in Directory.EnumerateFiles(Path.Combine(WebRoot, "Components"), "*.razor", SearchOption.AllDirectories))
        {
            string? previous = null;
            foreach (var line in File.ReadLines(path))
            {
                var key = Regex.Match(line, @"^\s*<[A-Z]\w*\b[^>]*@key=""([^""]+)""");
                var current = key.Success ? key.Groups[1].Value : null;
                (current != null && current == previous).ShouldBeFalse($"{path}: duplicate sibling key {current}");
                previous = current;
            }
        }
    }

    [Fact]
    public void Grid_tracks_do_not_conflict_with_column_widths()
    {
        foreach (var path in Directory.EnumerateFiles(Path.Combine(WebRoot, "Components"), "*.razor", SearchOption.AllDirectories))
        {
            foreach (Match grid in Regex.Matches(File.ReadAllText(path), @"<ClarityGrid\b[\s\S]*?</ClarityGrid>"))
            {
                if (!grid.Value.Contains("GridTemplateColumns=", StringComparison.Ordinal)) { continue; }
                Regex.IsMatch(grid.Value, """<(?:Property|Template)Column\b(?:"[^"]*"|[^">])*\bWidth=""").ShouldBeFalse(path);
            }
        }
    }

    [Fact]
    public void App_styles_are_limited_to_documented_framework_gaps()
    {
        string[] allowed =
        [
            ".skip-link", ".skip-link:not(:focus)", ".masthead", ".masthead .wordmark",
            ".account-details", ".fluent-layout-item[area=nav].navigation-pane", ".workspace",
            "#main-content > *", ".grid-container", ".data-region", ".scrollable-grid",
            ".client-directory .fluent-paginator", "pre", "code", "#blazor-error-ui"
        ];
        var css = Regex.Replace(File.ReadAllText(Path.Combine(WebRoot, "wwwroot", "app.css")), @"/\*[\s\S]*?\*/", "");
        foreach (Match rule in Regex.Matches(css, @"([^{}]+)\{([^{}]*)\}"))
        {
            foreach (var selector in rule.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                allowed.ShouldContain(selector, "Document the Fluent gap before adding an app-level style.");
            }
        }
        css.ShouldNotContain(".fluent-data-grid");
        css.ShouldNotContain("vertical-align:");
    }

    private static string FindRepository()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Directory.Packages.props"))) { return directory.FullName; }
        }
        throw new DirectoryNotFoundException("Cannot locate the repository for Fluent convention checks.");
    }
}
