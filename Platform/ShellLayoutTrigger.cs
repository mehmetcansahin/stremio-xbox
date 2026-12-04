using System;
using System.Collections.Generic;
using Stremio.Navigation;
using Windows.UI.Xaml;

namespace Stremio;

/// <summary>
/// Projects the single-window shell policy into XAML, including catalog-row
/// template namescopes. Weak registrations do not retain recycled item templates.
/// </summary>
public sealed class ShellLayoutTrigger : StateTriggerBase
{
    private static readonly List<WeakReference<ShellLayoutTrigger>> instances = new();
    private static ShellLayoutMetrics? current;

    public static readonly DependencyProperty StateProperty = DependencyProperty.Register(
        nameof(State), typeof(string), typeof(ShellLayoutTrigger),
        new PropertyMetadata(string.Empty, OnStateChanged));

    public string State
    {
        get => (string)GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    public ShellLayoutTrigger()
    {
        instances.Add(new WeakReference<ShellLayoutTrigger>(this));
    }

    internal static void Publish(ShellLayoutMetrics metrics)
    {
        current = metrics;
        for (int i = instances.Count - 1; i >= 0; i--)
        {
            if (instances[i].TryGetTarget(out ShellLayoutTrigger? trigger))
                trigger.Update();
            else
                instances.RemoveAt(i);
        }
    }

    private static void OnStateChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
        => ((ShellLayoutTrigger)sender).Update();

    private void Update() => SetActive(current is not null &&
        (State == current.GridState || State == current.DeviceState));
}
