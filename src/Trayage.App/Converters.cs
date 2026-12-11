using System.Globalization;
using System.Windows;
using System.Windows.Data;
using Trayage.App.ViewModels;
using Trayage.Core.Configuration;
using Trayage.Core.Inbox;
using Wpf.Ui.Controls;

namespace Trayage.App;

/// <summary>Returns the logical negation of a boolean.</summary>
public sealed class InverseBooleanConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is false;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is false;
}

/// <summary>Maps <c>false</c> to Visible and <c>true</c> to Collapsed.</summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Visibility v && v != Visibility.Visible;
}

/// <summary>Collapses an element when its bound string is null or empty.</summary>
public sealed class EmptyStringToCollapsedConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        string.IsNullOrEmpty(value as string) ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Projects one half of an inbox group header so the two can be styled differently — owner
/// de-emphasised, repository name emphasised — from the single string the collection view
/// hands us. <c>ConverterParameter</c> picks the half: "Owner" (which keeps its trailing
/// slash, so the two runs read as one path) or anything else for the name. A header with no
/// slash — the "Today"/"Yesterday" recency buckets, or a bare owner when grouping by owner —
/// yields an empty owner and the whole label as the name, rendering as a single label.
/// </summary>
public sealed class RepoSegmentConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var (owner, name) = RepositoryReference.Split(value as string);
        if (!string.Equals(parameter as string, "Owner", StringComparison.Ordinal))
        {
            return name;
        }

        return owner.Length == 0 ? string.Empty : owner + "/";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Resolves whether one inbox group is collapsed. A <see cref="CollectionViewGroup"/> carries no
/// such state, so it lives on the view model: this takes the group's name, the grouping in
/// effect, and the collapsed-key collection — the last of those purely so its change
/// notification re-evaluates the binding — and looks the group up.
///
/// <c>ConverterParameter="Symbol"</c> returns the disclosure chevron instead of a visibility, so
/// the header glyph and the group body can share one lookup.
/// </summary>
public sealed class GroupCollapsedConverter : IMultiValueConverter
{
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        var collapsed =
            values is [string name, InboxGrouping grouping, IEnumerable<string> keys, ..] &&
            keys.Contains(InboxViewModel.GroupKey(grouping, name), StringComparer.Ordinal);

        if (string.Equals(parameter as string, "Symbol", StringComparison.Ordinal))
        {
            return collapsed ? SymbolRegular.ChevronRight12 : SymbolRegular.ChevronDown12;
        }

        return collapsed ? Visibility.Collapsed : Visibility.Visible;
    }

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// The provider of an inbox group's first item, or null for an empty group. Replaces a direct
/// <c>Items[0].Provider</c> binding, whose indexer throws while a group is momentarily empty
/// during regrouping. Takes the group's items and its item count; the count is there purely so
/// its change notification re-evaluates the binding as the group fills.
/// </summary>
public sealed class GroupProviderConverter : IMultiValueConverter
{
    public object? Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture) =>
        values is [IEnumerable<object> items, ..]
            ? (items.FirstOrDefault() as InboxItemViewModel)?.Provider
            : null;

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
