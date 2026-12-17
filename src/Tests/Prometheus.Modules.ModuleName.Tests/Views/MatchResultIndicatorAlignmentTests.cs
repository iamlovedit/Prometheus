using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Xunit;

namespace Prometheus.Modules.ModuleName.Tests.Views
{
    public class MatchResultIndicatorAlignmentTests
    {
        private static readonly XNamespace Presentation =
            "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        private static readonly XNamespace Xaml =
            "http://schemas.microsoft.com/winfx/2006/xaml";

        [Fact]
        public void LivePlayerCard_KeepsConstantLayoutInsetAndUsesOverlayHighlightBorder()
        {
            var document = XDocument.Load(GetSourcePath(
                "Prometheus.Modules.Match", "Views", "Components", "MatchViewResources.xaml"));
            var cardStyle = Assert.Single(document
                .Descendants(Presentation + "Style")
                .Where(style => style.Attribute(Xaml + "Key")?.Value == "LivePlayerCard"));

            Assert.DoesNotContain(cardStyle.Descendants(Presentation + "DataTrigger")
                .SelectMany(trigger => trigger.Elements(Presentation + "Setter")),
                setter => setter.Attribute("Property")?.Value is "BorderThickness" or "Padding");

            var highlightBorder = Assert.Single(document
                .Descendants(Presentation + "Border")
                .Where(border => border.Attribute(Xaml + "Name")?.Value == "LivePlayerHighlightBorder"));
            Assert.Equal("False", highlightBorder.Attribute("IsHitTestVisible")?.Value);
            Assert.Equal("2", highlightBorder.Attribute("BorderThickness")?.Value);
        }

        [Fact]
        public void AppManifest_DeclaresPerMonitorV2DpiAwareness()
        {
            var document = XDocument.Load(GetSourcePath("Prometheus", "app.manifest"));
            XNamespace smi2005 = "http://schemas.microsoft.com/SMI/2005/WindowsSettings";
            XNamespace smi2016 = "http://schemas.microsoft.com/SMI/2016/WindowsSettings";

            Assert.Equal("true/pm", document.Descendants(smi2005 + "dpiAware").Single().Value);
            Assert.Equal("PerMonitorV2", document.Descendants(smi2016 + "dpiAwareness").Single().Value);
        }

        [Fact]
        public void LivePlayerResultStrip_EnablesLayoutRoundingAndPixelSnapping()
        {
            var document = XDocument.Load(GetSourcePath(
                "Prometheus.Modules.Match", "Views", "Components", "MatchViewResources.xaml"));
            var strip = Assert.Single(document
                .Descendants(Presentation + "ItemsControl")
                .Where(control => control.Attribute("ItemsSource")?.Value == "{Binding RecentResults}"));

            Assert.Equal("True", strip.Attribute("SnapsToDevicePixels")?.Value);
            Assert.Equal("True", strip.Attribute("UseLayoutRounding")?.Value);
            Assert.Equal("0,0,-2,0", strip.Attribute("Margin")?.Value);

            var emptyTrack = Assert.Single(strip.Parent!
                .Elements(Presentation + "Border")
                .Where(border => border.Attribute("Height")?.Value == "9"));
            Assert.Equal("True", emptyTrack.Attribute("UseLayoutRounding")?.Value);

            var championAvatar = Assert.Single(document
                .Descendants(Presentation + "Border")
                .Where(border => border.Attribute("Grid.Column")?.Value == "1" &&
                    border.Elements(Presentation + "Image").Any(image =>
                        image.Attribute("Source")?.Value == "{Binding ChampionIcon}")));
            Assert.Equal("42", championAvatar.Attribute("Width")?.Value);
            Assert.Equal("42", championAvatar.Attribute("Height")?.Value);

            var displayNameText = Assert.Single(document
                .Descendants(Presentation + "TextBlock")
                .Where(text => text.Attribute("Text")?.Value == "{Binding DisplayName}"));
            Assert.Equal("Grid", displayNameText.Parent?.Name.LocalName);
        }

        [Fact]
        public void WindowsAndCompanionResultStrip_EnableLayoutRounding()
        {
            var mainWindow = XDocument.Load(GetSourcePath(
                "Prometheus", "Views", "MainWindow.xaml"));
            Assert.Equal("True", mainWindow.Root?.Attribute("UseLayoutRounding")?.Value);

            var companionWindow = XDocument.Load(GetSourcePath(
                "Prometheus", "Views", "LcuCompanionWindow.xaml"));
            Assert.Equal("True", companionWindow.Root?.Attribute("UseLayoutRounding")?.Value);

            var strip = Assert.Single(companionWindow
                .Descendants(Presentation + "ItemsControl")
                .Where(control => control.Attribute("ItemsSource")?.Value == "{Binding RecentResults}"));
            Assert.Equal("True", strip.Attribute("SnapsToDevicePixels")?.Value);
            Assert.Equal("True", strip.Attribute("UseLayoutRounding")?.Value);
            Assert.Null(strip.Parent?.Attribute("VerticalAlignment"));
        }

        [Fact]
        public void MatchHistoryPreview_LegendAndResults_EnableAlignmentAndLayoutRounding()
        {
            var document = XDocument.Load(GetSourcePath(
                "Prometheus.Shared", "Views", "MatchHistoryView.xaml"));
            var results = Assert.Single(document
                .Descendants(Presentation + "ItemsControl")
                .Where(control => control.Attribute("ItemsSource")?.Value == "{Binding Preview.Results}"));

            Assert.Equal("True", results.Attribute("SnapsToDevicePixels")?.Value);
            Assert.Equal("True", results.Attribute("UseLayoutRounding")?.Value);

            var glyph = Assert.Single(results
                .Descendants(Presentation + "TextBlock")
                .Where(text => text.Attribute(Xaml + "Name")?.Value == "ResultGlyph"));
            Assert.Equal("×", glyph.Attribute("Text")?.Value);
            Assert.Contains(results.Descendants(Presentation + "Setter"), setter =>
                setter.Attribute("TargetName")?.Value == "ResultGlyph" &&
                setter.Attribute("Property")?.Value == "Text" &&
                setter.Attribute("Value")?.Value == "✓");

            var legendPanel = Assert.Single(document
                .Descendants(Presentation + "StackPanel")
                .Where(panel => panel.Attribute("Orientation")?.Value == "Horizontal" &&
                    panel.Elements(Presentation + "Ellipse").Count() == 2));

            Assert.All(legendPanel.Elements(Presentation + "Ellipse"), ellipse =>
                Assert.Equal("Center", ellipse.Attribute("VerticalAlignment")?.Value));
            Assert.All(legendPanel.Elements(Presentation + "TextBlock"), textBlock =>
                Assert.Equal("Center", textBlock.Attribute("VerticalAlignment")?.Value));
        }

        [Theory]
        [InlineData("Prometheus.Modules.Home", "Views", "HomeView.xaml")]
        [InlineData("Prometheus.Modules.Setting", "Views", "PreferenceView.xaml")]
        [InlineData("Prometheus.Modules.Match", "Views", "Components", "MatchHeaderView.xaml")]
        [InlineData("Prometheus.Modules.Match", "Views", "Components", "PostGameView.xaml")]
        public void StatusIndicatorDots_AlignAdjacentTextVertically(params string[] relativeSegments)
        {
            var document = XDocument.Load(GetSourcePath(relativeSegments));
            var dotPanels = document
                .Descendants(Presentation + "StackPanel")
                .Where(panel => panel.Attribute("Orientation")?.Value == "Horizontal" &&
                    panel.Elements(Presentation + "Ellipse").Any())
                .ToList();

            Assert.NotEmpty(dotPanels);
            Assert.All(dotPanels, panel =>
            {
                Assert.All(panel.Elements(Presentation + "Ellipse"), ellipse =>
                    Assert.Equal("Center", ellipse.Attribute("VerticalAlignment")?.Value));
                Assert.All(panel.Elements(Presentation + "TextBlock"), textBlock =>
                    Assert.Equal("Center", textBlock.Attribute("VerticalAlignment")?.Value));
            });
        }

        private static string GetSourcePath(params string[] relativeSegments)
        {
            return GetSourcePathFromFile(relativeSegments);
        }

        private static string GetSourcePathFromFile(
            string[] relativeSegments,
            [CallerFilePath] string testFilePath = "")
        {
            var segments = new List<string>
            {
                Path.GetDirectoryName(testFilePath)!,
                "..",
                "..",
                ".."
            };
            segments.AddRange(relativeSegments);
            return Path.GetFullPath(Path.Combine(segments.ToArray()));
        }
    }
}
