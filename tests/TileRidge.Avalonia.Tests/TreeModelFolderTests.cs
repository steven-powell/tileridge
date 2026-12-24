using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using TileRidge.Avalonia;
using TileRidge.Samples;
using TileRidge.Scene;
using Xunit;

namespace TileRidge.Avalonia.Tests;

/// <summary>
/// How a sample decides whether to draw its trees from model files.
///
/// Worth testing on its own because the alternative is launching a window and looking: the
/// wiring past this point is one assignment, but getting here wrong means the folder is quietly
/// ignored and the built-in shapes are drawn with no sign that anything was asked for.
/// </summary>
public class TreeModelFolderTests
{
    [Fact]
    public void The_flag_names_the_folder()
    {
        Assert.Equal(@"C:\models", TreeModelFolder.Find(["app.exe", "--tree-models", @"C:\models"]));
        Assert.Equal(@"C:\models", TreeModelFolder.Find(["app.exe", "--treemodels", @"C:\models"]));
    }

    [Fact]
    public void A_flag_with_nothing_after_it_names_nothing()
    {
        // Rather than reading past the end of the arguments, which is the obvious way to write
        // this loop and the obvious way for it to throw on somebody's command line.
        Assert.Null(TreeModelFolder.Find(["app.exe", "--tree-models"]));
    }

    [Fact]
    public void With_no_flag_and_no_variable_nothing_is_named()
    {
        var was = Environment.GetEnvironmentVariable(TreeModelFolder.Variable);
        try
        {
            Environment.SetEnvironmentVariable(TreeModelFolder.Variable, null);
            Assert.Null(TreeModelFolder.Find(["app.exe", "--basemap", "1"]));
        }
        finally { Environment.SetEnvironmentVariable(TreeModelFolder.Variable, was); }
    }

    [Fact]
    public void The_variable_is_read_when_the_command_line_says_nothing()
    {
        var was = Environment.GetEnvironmentVariable(TreeModelFolder.Variable);
        try
        {
            Environment.SetEnvironmentVariable(TreeModelFolder.Variable, @"C:\from-the-environment");
            Assert.Equal(@"C:\from-the-environment", TreeModelFolder.Find(["app.exe"]));
            // And the command line wins, so one run can be pointed somewhere else.
            Assert.Equal(@"C:\from-the-flag",
                TreeModelFolder.Find(["app.exe", "--tree-models", @"C:\from-the-flag"]));
            // Blank is the same as unset, which is what an empty variable in a .cmd file means.
            Environment.SetEnvironmentVariable(TreeModelFolder.Variable, "   ");
            Assert.Null(TreeModelFolder.Find(["app.exe"]));
        }
        finally { Environment.SetEnvironmentVariable(TreeModelFolder.Variable, was); }
    }

    [Fact]
    public void A_folder_that_cannot_be_read_is_reported_and_passed_over()
    {
        // A sample that will not start because of a mistyped path is worse than one that says
        // so and draws the built-in trees.
        var said = new List<string>();
        var set = TreeModelFolder.Load(
            ["app.exe", "--tree-models", Path.Combine(Path.GetTempPath(), "no-such-folder-" + Guid.NewGuid())],
            said.Add);
        Assert.Null(set);
        Assert.Contains(said, line => line.Contains("built-in", StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public void A_folder_named_in_the_environment_reaches_the_engine()
    {
        // The end of the wiring, which nothing else covers: resolving the folder is tested
        // above and the models are tested in the core suite, but that the panel actually hands
        // the set to the engine was until now only visible by launching a window and looking.
        var folder = Path.Combine(Path.GetTempPath(), "tileridge-models-" + Guid.NewGuid());
        Directory.CreateDirectory(folder);
        var was = Environment.GetEnvironmentVariable(TreeModelFolder.Variable);
        try
        {
            // One triangle standing a metre tall, named so the convention calls it a conifer.
            File.WriteAllText(Path.Combine(folder, "pine.obj"),
                "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
            Environment.SetEnvironmentVariable(TreeModelFolder.Variable, folder);

            var map = new TileRidgeControl { Width = 800, Height = 600 };
            Assert.Same(TreeModelSet.BuiltIn, map.Engine.Trees.Models);

            var window = new Window { Width = 900, Height = 700, Content = new MapSamplePanel(map).Build() };
            window.Show();

            Assert.NotSame(TreeModelSet.BuiltIn, map.Engine.Trees.Models);
            var conifer = map.Engine.Trees.Models.Variant(TreeSpecies.Conifer, 1u);
            Assert.Equal("pine.obj", conifer.Name);
            // And a species the folder says nothing about keeps its own built-in shape.
            Assert.Equal("built-in Palm", map.Engine.Trees.Models.Variant(TreeSpecies.Palm, 1u).Name);
        }
        finally
        {
            Environment.SetEnvironmentVariable(TreeModelFolder.Variable, was);
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void A_folder_with_no_models_in_it_is_passed_over_too()
    {
        var empty = Path.Combine(Path.GetTempPath(), "tileridge-empty-" + Guid.NewGuid());
        Directory.CreateDirectory(empty);
        try
        {
            var said = new List<string>();
            Assert.Null(TreeModelFolder.Load(["app.exe", "--tree-models", empty], said.Add));
            Assert.NotEmpty(said);
        }
        finally { Directory.Delete(empty, recursive: true); }
    }
}
