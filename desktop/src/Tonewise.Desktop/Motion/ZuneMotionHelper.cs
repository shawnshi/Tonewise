using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI.ViewManagement;

namespace Tonewise.Desktop.Motion;

public static class ZuneMotionHelper
{
    private sealed class GenerationCounter
    {
        public int Value;
    }

    private static readonly ConditionalWeakTable<UIElement, GenerationCounter> ElementGenerations = new();

    private static volatile bool _cachedAnimationsEnabled = true;
    private static int _uiSettingsInitialized;
    private static UISettings? _uiSettingsInstance;

    private static void EnsureUiSettingsSubscription()
    {
        if (Interlocked.CompareExchange(ref _uiSettingsInitialized, 1, 0) != 0) return;
        try
        {
            var settings = new UISettings();
            _uiSettingsInstance = settings;
            _cachedAnimationsEnabled = settings.AnimationsEnabled;
            settings.AnimationsEnabledChanged += (s, _) =>
            {
                try
                {
                    _cachedAnimationsEnabled = s.AnimationsEnabled;
                }
                catch
                {
                    _cachedAnimationsEnabled = true;
                }
            };
        }
        catch
        {
            _cachedAnimationsEnabled = true;
        }
    }

    public static bool IsMotionEnabled()
    {
        EnsureUiSettingsSubscription();
        return _cachedAnimationsEnabled;
    }

    public static void PlayStaggeredEntrance(UIElement? headerElement, UIElement? contentElement, float horizontalOffset = 14f, int durationMs = 120)
    {
        if (headerElement is null && contentElement is null) return;

        if (!IsMotionEnabled())
        {
            SnapVisual(headerElement, 1f);
            SnapVisual(contentElement, 1f);
            return;
        }

        int clampedDuration = Math.Clamp(durationMs, 60, 260);
        if (headerElement is not null)
        {
            AnimateSlideIn(headerElement, MathF.Round(horizontalOffset * 0.6f), durationMs: clampedDuration, delayMs: 0);
        }
        if (contentElement is not null)
        {
            int contentDelay = headerElement is null ? 0 : 25;
            AnimateSlideIn(contentElement, MathF.Round(horizontalOffset), durationMs: clampedDuration, delayMs: contentDelay);
        }
    }

    public static void AnimateOpacity(UIElement? element, float targetOpacity, int durationMs = 200)
    {
        if (element is null) return;
        float clamped = Math.Clamp(targetOpacity, 0f, 1f);

        if (!IsMotionEnabled())
        {
            SnapVisual(element, clamped);
            return;
        }

        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = visual.Compositor;
            var anim = compositor.CreateScalarKeyFrameAnimation();
            anim.InsertKeyFrame(1.0f, clamped, compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1.0f)));
            anim.Duration = TimeSpan.FromMilliseconds(Math.Max(60, durationMs));
            visual.StartAnimation("Opacity", anim);
        }
        catch
        {
            element.Opacity = clamped;
        }
    }

    private static void AnimateSlideIn(UIElement element, float startOffsetX, int durationMs, int delayMs)
    {
        try
        {
            var counter = ElementGenerations.GetOrCreateValue(element);
            int generation = ++counter.Value;

            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = visual.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1.0f));

            var transAnim = compositor.CreateVector3KeyFrameAnimation();
            transAnim.InsertKeyFrame(0.0f, new Vector3(MathF.Round(startOffsetX), 0f, 0f));
            transAnim.InsertKeyFrame(1.0f, Vector3.Zero, ease);
            transAnim.Duration = TimeSpan.FromMilliseconds(durationMs);
            if (delayMs > 0) transAnim.DelayTime = TimeSpan.FromMilliseconds(delayMs);

            var opAnim = compositor.CreateScalarKeyFrameAnimation();
            opAnim.InsertKeyFrame(0.0f, 0.0f);
            opAnim.InsertKeyFrame(1.0f, 1.0f, ease);
            opAnim.Duration = TimeSpan.FromMilliseconds(durationMs);
            if (delayMs > 0) opAnim.DelayTime = TimeSpan.FromMilliseconds(delayMs);

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            visual.StartAnimation("Translation", transAnim);
            visual.StartAnimation("Opacity", opAnim);
            batch.End();

            batch.Completed += (_, _) =>
            {
                try
                {
                    if (counter.Value != generation) return;
                    visual.StopAnimation("Translation");
                    visual.StopAnimation("Opacity");
                    visual.Properties.InsertVector3("Translation", Vector3.Zero);
                    visual.Opacity = 1f;
                    // Releasing Composition Translation restores subpixel ClearType DirectWrite crispness on resting views
                    ElementCompositionPreview.SetIsTranslationEnabled(element, false);
                }
                catch
                {
                    element.Opacity = 1.0;
                }
                finally
                {
                    batch.Dispose();
                }
            };
        }
        catch
        {
            element.Opacity = 1.0;
        }
    }

    public static void PlayCrossfadeSwap(UIElement? incoming, UIElement? outgoing = null, int durationMs = 180)
    {
        if (incoming is null && outgoing is null) return;
        if (!IsMotionEnabled())
        {
            SnapVisual(incoming, 1f);
            if (outgoing is not null && !ReferenceEquals(outgoing, incoming)) SnapVisual(outgoing, 0f);
            return;
        }

        int clamped = Math.Clamp(durationMs, 80, 320);
        if (outgoing is not null && !ReferenceEquals(outgoing, incoming) && outgoing.Visibility == Visibility.Visible)
        {
            try
            {
                var outCounter = ElementGenerations.GetOrCreateValue(outgoing);
                int outGen = ++outCounter.Value;
                var outVisual = ElementCompositionPreview.GetElementVisual(outgoing);
                var outComp = outVisual.Compositor;
                var outEase = outComp.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0.0f), new Vector2(1.0f, 1.0f));
                var outAnim = outComp.CreateScalarKeyFrameAnimation();
                outAnim.InsertKeyFrame(0.0f, outVisual.Opacity);
                outAnim.InsertKeyFrame(1.0f, 0.0f, outEase);
                outAnim.Duration = TimeSpan.FromMilliseconds(Math.Max(70, clamped - 30));

                var outBatch = outComp.CreateScopedBatch(CompositionBatchTypes.Animation);
                outVisual.StartAnimation("Opacity", outAnim);
                outBatch.End();
                outBatch.Completed += (_, _) =>
                {
                    try
                    {
                        if (outCounter.Value != outGen) return;
                        outVisual.StopAnimation("Opacity");
                        outVisual.Opacity = 1f;
                    }
                    catch { }
                    finally { outBatch.Dispose(); }
                };
            }
            catch { }
        }

        if (incoming is not null)
        {
            try
            {
                var counter = ElementGenerations.GetOrCreateValue(incoming);
                int generation = ++counter.Value;
                var visual = ElementCompositionPreview.GetElementVisual(incoming);
                var compositor = visual.Compositor;
                var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1.0f));

                if (incoming is FrameworkElement fe && fe.ActualWidth > 1 && fe.ActualHeight > 1)
                {
                    visual.CenterPoint = new Vector3((float)(fe.ActualWidth * 0.5), (float)(fe.ActualHeight * 0.5), 0f);
                }

                var opAnim = compositor.CreateScalarKeyFrameAnimation();
                opAnim.InsertKeyFrame(0.0f, 0.0f);
                opAnim.InsertKeyFrame(1.0f, 1.0f, ease);
                opAnim.Duration = TimeSpan.FromMilliseconds(clamped);

                ElementCompositionPreview.SetIsTranslationEnabled(incoming, true);
                var transAnim = compositor.CreateVector3KeyFrameAnimation();
                transAnim.InsertKeyFrame(0.0f, new Vector3(0f, 6f, 0f));
                transAnim.InsertKeyFrame(1.0f, Vector3.Zero, ease);
                transAnim.Duration = TimeSpan.FromMilliseconds(clamped);

                var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
                scaleAnim.InsertKeyFrame(0.0f, new Vector3(0.985f, 0.985f, 1f));
                scaleAnim.InsertKeyFrame(1.0f, Vector3.One, ease);
                scaleAnim.Duration = TimeSpan.FromMilliseconds(clamped);

                var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                visual.StartAnimation("Opacity", opAnim);
                visual.StartAnimation("Translation", transAnim);
                visual.StartAnimation("Scale", scaleAnim);
                batch.End();

                batch.Completed += (_, _) =>
                {
                    try
                    {
                        if (counter.Value != generation) return;
                        visual.StopAnimation("Opacity");
                        visual.StopAnimation("Translation");
                        visual.StopAnimation("Scale");
                        visual.Properties.InsertVector3("Translation", Vector3.Zero);
                        visual.Scale = Vector3.One;
                        visual.Opacity = 1f;
                        ElementCompositionPreview.SetIsTranslationEnabled(incoming, false);
                    }
                    catch { incoming.Opacity = 1.0; }
                    finally { batch.Dispose(); }
                };
            }
            catch
            {
                incoming.Opacity = 1.0;
            }
        }
    }

    public static void PlayDrawerSlide(UIElement? drawer, float offsetX = 24f, int durationMs = 190)
    {
        if (drawer is null) return;
        if (!IsMotionEnabled())
        {
            SnapVisual(drawer, 1f);
            return;
        }
        AnimateSlideIn(drawer, MathF.Round(offsetX), Math.Clamp(durationMs, 80, 280), delayMs: 0);
    }

    public static void PlayToastEntrance(UIElement? toast, int durationMs = 180)
    {
        if (toast is null) return;
        if (!IsMotionEnabled())
        {
            SnapVisual(toast, 1f);
            return;
        }

        try
        {
            var counter = ElementGenerations.GetOrCreateValue(toast);
            int generation = ++counter.Value;
            ElementCompositionPreview.SetIsTranslationEnabled(toast, true);
            var visual = ElementCompositionPreview.GetElementVisual(toast);
            var compositor = visual.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1.0f));
            int clamped = Math.Clamp(durationMs, 80, 260);

            var transAnim = compositor.CreateVector3KeyFrameAnimation();
            transAnim.InsertKeyFrame(0.0f, new Vector3(0f, 12f, 0f));
            transAnim.InsertKeyFrame(1.0f, Vector3.Zero, ease);
            transAnim.Duration = TimeSpan.FromMilliseconds(clamped);

            var opAnim = compositor.CreateScalarKeyFrameAnimation();
            opAnim.InsertKeyFrame(0.0f, 0.0f);
            opAnim.InsertKeyFrame(1.0f, 1.0f, ease);
            opAnim.Duration = TimeSpan.FromMilliseconds(clamped);

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            visual.StartAnimation("Translation", transAnim);
            visual.StartAnimation("Opacity", opAnim);
            batch.End();

            batch.Completed += (_, _) =>
            {
                try
                {
                    if (counter.Value != generation) return;
                    visual.StopAnimation("Translation");
                    visual.StopAnimation("Opacity");
                    visual.Properties.InsertVector3("Translation", Vector3.Zero);
                    visual.Opacity = 1f;
                    ElementCompositionPreview.SetIsTranslationEnabled(toast, false);
                }
                catch { toast.Opacity = 1.0; }
                finally { batch.Dispose(); }
            };
        }
        catch
        {
            toast.Opacity = 1.0;
        }
    }

    public static void PulseScale(FrameworkElement? target, float dipScale = 0.92f)
    {
        if (target is null || !IsMotionEnabled()) return;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(target);
            float w = (float)Math.Max(1.0, target.ActualWidth);
            float h = (float)Math.Max(1.0, target.ActualHeight);
            visual.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
            var compositor = visual.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0.0f), new Vector2(0.2f, 1.0f));

            var anim = compositor.CreateVector3KeyFrameAnimation();
            anim.InsertKeyFrame(0.0f, Vector3.One);
            anim.InsertKeyFrame(0.35f, new Vector3(dipScale, dipScale, 1f), ease);
            anim.InsertKeyFrame(1.0f, Vector3.One, ease);
            anim.Duration = TimeSpan.FromMilliseconds(160);
            visual.StartAnimation("Scale", anim);
        }
        catch
        {
            // Non-fatal micro-interaction
        }
    }

    public static void AnimateHoverLift(
        FrameworkElement? target,
        bool lifted,
        float liftScale = 1.022f,
        float liftY = -2f,
        int durationMs = 150)
    {
        if (target is null) return;
        if (!IsMotionEnabled())
        {
            SnapVisual(target, 1f);
            return;
        }

        try
        {
            var counter = ElementGenerations.GetOrCreateValue(target);
            int generation = ++counter.Value;

            ElementCompositionPreview.SetIsTranslationEnabled(target, true);
            var visual = ElementCompositionPreview.GetElementVisual(target);
            var compositor = visual.Compositor;
            using var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1.0f));
            float w = (float)Math.Max(1.0, target.ActualWidth);
            float h = (float)Math.Max(1.0, target.ActualHeight);
            visual.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);

            int clamped = Math.Clamp(durationMs, 80, 260);
            Vector3 targetScale = lifted ? new Vector3(liftScale, liftScale, 1f) : Vector3.One;
            Vector3 targetTranslation = lifted ? new Vector3(0f, liftY, 0f) : Vector3.Zero;

            using var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
            scaleAnim.InsertKeyFrame(1.0f, targetScale, ease);
            scaleAnim.Duration = TimeSpan.FromMilliseconds(clamped);

            using var transAnim = compositor.CreateVector3KeyFrameAnimation();
            transAnim.InsertKeyFrame(1.0f, targetTranslation, ease);
            transAnim.Duration = TimeSpan.FromMilliseconds(clamped);

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            visual.StartAnimation("Scale", scaleAnim);
            visual.StartAnimation("Translation", transAnim);
            batch.End();

            batch.Completed += (_, _) =>
            {
                try
                {
                    if (counter.Value != generation) return;
                    if (!lifted)
                    {
                        visual.StopAnimation("Scale");
                        visual.StopAnimation("Translation");
                        visual.Scale = Vector3.One;
                        visual.Properties.InsertVector3("Translation", Vector3.Zero);
                        // Releasing Composition Translation restores subpixel ClearType DirectWrite crispness.
                        ElementCompositionPreview.SetIsTranslationEnabled(target, false);
                    }
                }
                catch
                {
                    // Non-fatal hover restore
                }
                finally
                {
                    batch.Dispose();
                }
            };
        }
        catch
        {
            // Non-fatal hover animation
        }
    }

    public static void PlayHighlightPulse(FrameworkElement? target, int durationMs = 360)
    {
        if (target is null || !IsMotionEnabled()) return;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(target);
            float w = (float)Math.Max(1.0, target.ActualWidth);
            float h = (float)Math.Max(1.0, target.ActualHeight);
            visual.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
            var compositor = visual.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1.0f));
            int clamped = Math.Clamp(durationMs, 180, 600);

            var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
            scaleAnim.InsertKeyFrame(0.0f, Vector3.One);
            scaleAnim.InsertKeyFrame(0.35f, new Vector3(1.015f, 1.015f, 1f), ease);
            scaleAnim.InsertKeyFrame(1.0f, Vector3.One, ease);
            scaleAnim.Duration = TimeSpan.FromMilliseconds(clamped);

            var opAnim = compositor.CreateScalarKeyFrameAnimation();
            opAnim.InsertKeyFrame(0.0f, 1.0f);
            opAnim.InsertKeyFrame(0.25f, 0.65f, ease);
            opAnim.InsertKeyFrame(1.0f, 1.0f, ease);
            opAnim.Duration = TimeSpan.FromMilliseconds(clamped);

            visual.StartAnimation("Scale", scaleAnim);
            visual.StartAnimation("Opacity", opAnim);
        }
        catch
        {
            // Non-fatal highlight pulse
        }
    }

    private static void SnapVisual(UIElement? element, float opacity)
    {
        if (element is null) return;
        try
        {
            var counter = ElementGenerations.GetOrCreateValue(element);
            counter.Value++;
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Translation");
            visual.StopAnimation("Opacity");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Opacity = opacity;
            ElementCompositionPreview.SetIsTranslationEnabled(element, false);
        }
        catch
        {
            element.Opacity = opacity;
        }
    }
}
