using System.Collections.Concurrent;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;
using RelaxDesk.Core.Localization;

namespace RelaxDesk.SharedUI;

// Explicitly binds presentation properties; never translates arbitrary user data or protocol values.
public static class LocalizedText
{
    private static readonly ConcurrentDictionary<(Type TargetType, string Property), DependencyProperty?> PropertyCache = new();

    private static DependencyProperty? ResolveProperty(Type targetType, string property) =>
        PropertyCache.GetOrAdd((targetType, property), static key =>
            DependencyPropertyDescriptor.FromName(key.Property, key.TargetType, key.TargetType)?.DependencyProperty);

    private static bool ArgumentsEqual(object?[] a, object?[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (!Equals(a[i], b[i])) return false;
        return true;
    }

    public static T Bind<T>(T target, string property, Func<string> translate) where T : class
    {
        if (target is DependencyObject element && ResolveProperty(target.GetType(), property) is { } dp)
            BindingOperations.SetBinding(element, dp, new Binding(nameof(Message.Value))
            { Source = new Message(translate), Mode = BindingMode.OneWay });
        else target.GetType().GetProperty(property)?.SetValue(target, translate());
        return target;
    }
    public static T Bind<T>(T target, string property, string key, params object?[] arguments) where T : class
    {
        if (target is DependencyObject element && ResolveProperty(target.GetType(), property) is { } dp)
        {
            if (BindingOperations.GetBinding(element, dp)?.Source is Message current &&
                current.Key == key && ArgumentsEqual(current.Arguments, arguments)) return target;
            BindingOperations.SetBinding(element, dp, new Binding(nameof(Message.Value))
            { Source = new Message(key, arguments), Mode = BindingMode.OneWay });
        }
        else target.GetType().GetProperty(property)?.SetValue(target, Strings.Format(key, arguments));
        return target;
    }

    // Returns the localization key currently bound to a property, or null for literal/unbound values.
    public static string? KeyOf(DependencyObject element, DependencyProperty property) =>
        BindingOperations.GetBinding(element, property)?.Source is Message { Key.Length: > 0 } message ? message.Key : null;

    private sealed class Message : INotifyPropertyChanged
    {
        public string Key { get; }
        public object?[] Arguments { get; }
        private readonly Func<string>? _translate;
        public string Value => _translate?.Invoke() ?? Strings.Format(Key, Arguments);
        public event PropertyChangedEventHandler? PropertyChanged;
        public Message(string key, object?[] arguments)
        {
            Key = key; Arguments = arguments;
            WeakEventManager<LocalizationManager, EventArgs>.AddHandler(LocalizationManager.Current, nameof(LocalizationManager.LanguageChanged), Changed);
        }
        public Message(Func<string> factory) : this(string.Empty, []) => _translate = factory;

        private void Changed(object? sender, EventArgs args)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.CheckAccess())
                dispatcher.BeginInvoke(() => PropertyChanged?.Invoke(this, new(nameof(Value))));
            else PropertyChanged?.Invoke(this, new(nameof(Value)));
        }
    }
}

public sealed class Loc : INotifyPropertyChanged
{
    public static Loc Instance { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    private Loc()
    {
        LocalizationManager.Current.LanguageChanged += (_, _) => RaiseChanged();
    }

    public string this[string key] => LocalizationManager.Current.Get(key);

    private void RaiseChanged()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            dispatcher.BeginInvoke(() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(Binding.IndexerName)));
        else
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(Binding.IndexerName));
    }
}

[MarkupExtensionReturnType(typeof(object))]
public sealed class LocExtension : MarkupExtension
{
    public LocExtension() { }
    public LocExtension(string key) => Key = key;

    [ConstructorArgument("key")]
    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        if (string.IsNullOrEmpty(Key)) return string.Empty;
        var binding = new Binding($"[{Key}]")
        {
            Source = Loc.Instance,
            Mode = BindingMode.OneWay
        };
        return binding.ProvideValue(serviceProvider);
    }
}
