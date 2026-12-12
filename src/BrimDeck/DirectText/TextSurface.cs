using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace BrimDeck;

internal static class TextSurface
{
    // Lets a detached overlay host (such as the rebound notice's content slot over its self-drawn backdrop) declare the plain
    // opaque surface color drawn directly beneath it without wrapping the slot in a layout-invalidating Border.
    internal static readonly DependencyProperty DeclaredGroundProperty = DependencyProperty.RegisterAttached(
        "DeclaredGround", typeof(Color?), typeof(TextSurface), new PropertyMetadata(null));
    internal static void SetDeclaredGround(DependencyObject target, Color? color) => target.SetValue(DeclaredGroundProperty, color);

    private static void AppendPlacement(ref Matrix matrix, Visual child)
    {
        if (VisualTreeHelper.GetTransform(child) is { } transform) matrix.Append(transform.Value);
        var offset = VisualTreeHelper.GetOffset(child);
        matrix.Translate(offset.X, offset.Y);
    }

    private static Rect Bounds(Visual child, Dictionary<Visual, Rect>? cache)
    {
        if (cache != null && cache.TryGetValue(child, out var bounds)) return bounds;
        bounds = VisualTreeHelper.GetDescendantBounds(child);
        if (cache != null) cache[child] = bounds;
        return bounds;
    }

    // A page's combined bounds can reach the toolbar even where there is no artwork:
    // the glow on the left extends upwards, while the list on the right starts below it.
    // Check those two levels separately, retaining the conservative answer for any
    // actual overlap, effect or painted container.
    private static bool GridClear(Visual visual, Rect area, int depth, Dictionary<Visual, Rect>? cache)
    {
        if (depth == 0 || visual is not Grid { Background: null, Effect: null, ShowGridLines: false } ||
            visual.GetType() != typeof(Grid) || !VisualTreeHelper.GetContentBounds(visual).IsEmpty) return false;
        var placement = Matrix.Identity;
        AppendPlacement(ref placement, visual);
        if (!placement.HasInverse) return false;
        placement.Invert();
        area.Transform(placement);
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
        {
            var child = (Visual)VisualTreeHelper.GetChild(visual, i);
            if (child is UIElement { Visibility: not Visibility.Visible }) continue;
            if (child is UIElement { Effect: not null }) return false;
            var bounds = Bounds(child, cache);
            if (bounds.IsEmpty) continue;
            var matrix = Matrix.Identity;
            AppendPlacement(ref matrix, child);
            bounds.Transform(matrix);
            if (area.IntersectsWith(bounds) && !GridClear(child, area, depth - 1, cache)) return false;
        }
        return true;
    }

    // A previous sibling can paint behind this line (album art, a moving capsule, a chart).
    // Only use LCD coverage when the visual path proves there is a plain opaque fill beneath it.
    internal static Color? Behind(Visual owner, Dictionary<Visual, Rect>? siblingBounds = null)
    {
        if (TextOptions.GetTextRenderingMode(owner) == TextRenderingMode.Grayscale) return null;
        if (Window.GetWindow(owner) is { } windowOwner &&
            (windowOwner.Opacity < 1 || windowOwner.OpacityMask != null || windowOwner.Effect != null)) return null;
        Color? ground = null;
        Visual? baseLayer = null;
        List<Color>? layers = null;
        for (Visual? node = owner; node != null; node = VisualTreeHelper.GetParent(node) as Visual)
        {
            if (node is UIElement { Opacity: < 1 } or UIElement { OpacityMask: not null } or UIElement { Effect: not null }) return null;
            if (node is IslandBorder island && (island.SurfaceOpacity < 1 || island.MaterialOpacity > 0 &&
                (island.Gradient != null || island.Decor != null || island.Pattern != null))) return null;
            if (ground.HasValue) continue;
            if (node is DependencyObject dObj && dObj.GetValue(DeclaredGroundProperty) is Color declared && declared.A == 255)
            {
                ground = declared; baseLayer = node; continue;
            }
            Brush? background = node switch { Border border => border.Background, Panel panel => panel.Background, TextBlock block => block.Background, Window window => window.Background, _ => null };
            if (background == null || background.Opacity == 0 || background is SolidColorBrush { Color.A: 0 }) continue;
            // The island keeps its brush so it can animate between the indicator and
            // panel. Its ordinary opaque resting color is just as definite as a frozen fill.
            if (background is not SolidColorBrush solid || !solid.IsFrozen &&
                (node is not IslandBorder || solid.HasAnimatedProperties)) return null;
            var color = solid.Color;
            color.A = (byte)Math.Round(color.A * solid.Opacity);
            if (color.A < 255) (layers ??= []).Add(color);
            else { ground = color; baseLayer = node; }
        }
        if (ground is not { } result) return null;
        // Only inspect sibling artwork when there is an opaque base to composite on.
        // Transparent panels and unknown surfaces need no geometry walk on resize.
        var localBounds = owner is FrameworkElement elementWithSize ? new Rect(elementWithSize.RenderSize) : Rect.Empty;
        var placement = Matrix.Identity;
        for (Visual? node = owner, child = null; node != null; child = node, node = VisualTreeHelper.GetParent(node) as Visual)
        {
            if (child != null) AppendPlacement(ref placement, child);
            if (node is Panel && child != null)
            {
                var area = Rect.Transform(localBounds, placement);
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                {
                    var other = (Visual)VisualTreeHelper.GetChild(node, i);
                    if (other == child) break;
                    if (other is UIElement { Visibility: not Visibility.Visible }) continue;
                    if (area.IsEmpty) return null;
                    // A sibling clipped to its RenderSize with no effect cannot paint outside that box: if our area
                    // does not touch it, skip the expensive GetDescendantBounds walk over its visual subtree.
                    if (other is FrameworkElement { ClipToBounds: true, Effect: null } clipped)
                    {
                        var siblingMatrix = Matrix.Identity;
                        AppendPlacement(ref siblingMatrix, other);
                        var clipBox = Rect.Transform(VisualTreeHelper.GetClip(other)?.Bounds ?? new Rect(clipped.RenderSize), siblingMatrix);
                        if (!area.IntersectsWith(clipBox)) continue;
                    }
                    var bounds = Bounds(other, siblingBounds);
                    if (bounds.IsEmpty) continue;
                    if (other is UIElement { Effect: not null })
                        bounds = other.TransformToAncestor(node).TransformBounds(bounds);
                    else
                    {
                        var sibling = Matrix.Identity;
                        AppendPlacement(ref sibling, other);
                        bounds = Rect.Transform(bounds, sibling);
                    }
                    if (area.IntersectsWith(bounds) && !GridClear(other, area, 2, siblingBounds)) return null;
                }
            }
            if (node == baseLayer) break;
        }
        if (layers == null) return ground;
        for (int i = layers.Count - 1; i >= 0; i--)
        {
            var over = layers[i];
            byte Mix(byte front, byte back) => (byte)((front * over.A + back * (255 - over.A) + 127) / 255);
            result = Color.FromRgb(Mix(over.R, result.R), Mix(over.G, result.G), Mix(over.B, result.B));
        }
        return result;
    }
}
