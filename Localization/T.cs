using System.Windows.Markup;

namespace Tidy.L10n;

/// <summary>XAML: <c>Text="{l:T main.search}"</c> (xmlns:l="clr-namespace:Tidy.L10n")</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class T : MarkupExtension
{
    public T() { }
    public T(string key) { Key = key; }
    [ConstructorArgument("key")] public string Key { get; set; }
    public override object ProvideValue(IServiceProvider sp) => Loc.T(Key);
}
