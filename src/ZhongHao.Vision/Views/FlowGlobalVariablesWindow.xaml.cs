using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Globalization;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class FlowGlobalVariablesWindow : Window
{
    private readonly ObservableCollection<FlowGlobalVariable> _variables;

    internal FlowGlobalVariablesWindow(IEnumerable<FlowGlobalVariable> variables, IReadOnlyDictionary<string, string>? current = null)
    {
        _variables = new(variables.Select(item => new FlowGlobalVariable { Name = item.Name, Type = item.Type, InitialValue = item.InitialValue }));
        InitializeComponent();
        CurrentColumn.Binding = new Binding(nameof(FlowGlobalVariable.Name)) { Mode = BindingMode.OneWay, Converter = new Snapshot(current) };
        VariablesGrid.ItemsSource = _variables;
    }

    private sealed class Snapshot(IReadOnlyDictionary<string, string>? values) : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is string name && values?.TryGetValue(name, out var saved) == true
                ? saved.Length > 80 ? saved[..80] + "…" : saved : "—";
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }

    private void Cell_Focused(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus is FrameworkElement { DataContext: FlowGlobalVariable row }) VariablesGrid.SelectedItem = row;
    }

    internal List<FlowGlobalVariable> Variables => _variables.ToList();

    private void AddVariable_Click(object sender, RoutedEventArgs e)
    {
        var row = new FlowGlobalVariable();
        _variables.Add(row);
        Feedback.Text = "";
        FocusField(row, 0);
    }

    private void FocusField(FlowGlobalVariable row, int column)
    {
        VariablesGrid.SelectedItem = row;
        VariablesGrid.ScrollIntoView(row, VariablesGrid.Columns[column]);
        VariablesGrid.UpdateLayout();
        if (VariablesGrid.Columns[column].GetCellContent(row) is { } cell)
            cell.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private void RemoveVariable_Click(object sender, RoutedEventArgs e)
    {
        if (VariablesGrid.SelectedItem is FlowGlobalVariable row) _variables.Remove(row);
        Feedback.Text = "";
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (!VariablesGrid.CommitEdit(DataGridEditingUnit.Cell, true)
            || !VariablesGrid.CommitEdit(DataGridEditingUnit.Row, true)) return;
        if (ProjectWorkflowBindings.ValidateGlobalVariables(_variables, out int row, out bool invalidValue) is string error)
        {
            Feedback.Text = error;
            if (row >= 0) FocusField(_variables[row], invalidValue ? 2 : 0);
            return;
        }
        foreach (var variable in _variables)
        {
            variable.Name = variable.Name.Trim();
            variable.InitialValue = FlowVariableValues.Normalize(variable.Name, variable.Type, variable.InitialValue);
        }
        DialogResult = true;
    }
}
