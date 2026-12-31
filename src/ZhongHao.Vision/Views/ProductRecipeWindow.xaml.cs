using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using ZhongHao.Vision.Services;
using ZhongHao.Vision.ViewModels;

namespace ZhongHao.Vision.Views;

public partial class ProductRecipeWindow : Window
{
    private readonly MainViewModel _viewModel;
    private bool _working;

    internal ProductRecipeWindow(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        ActiveRecipeText.Text = $"当前配方 · {_viewModel.ActiveProductRecipeName}";
        try { RefreshRecipes(_viewModel.ActiveProductRecipe.Id); }
        catch (Exception ex) { Feedback.Text = $"配方列表读取失败。{ex.Message}"; }
        UpdateButtons();
    }

    private void RefreshRecipes(string id)
    {
        var recipes = _viewModel.GetProductRecipes();
        RecipeList.ItemsSource = recipes;
        RecipeList.SelectedItem = recipes.FirstOrDefault(recipe => recipe.Id == id);
    }

    private async void Copy_Click(object sender, RoutedEventArgs e)
    {
        var existing = RecipeList.Items.OfType<ProductRecipe>().ToArray();
        var dialog = new InputDialog("复制产品配方", $"复制「{_viewModel.ActiveProductRecipeName}」为", "",
            value => ProductRecipeService.NameError(value, existing)) { Owner = this, Topmost = false };
        var separate = new CheckBox
        {
            Content = "为副本单独存放流程 CSV 和图片", IsChecked = true,
            Margin = new Thickness(0, 10, 0, 4)
        };
        dialog.OptionHost.Content = new StackPanel
        {
            Children =
            {
                separate, new TextBlock
                {
                    Text = "取消勾选时写入公共目录。节点指定的绝对路径保持不变。",
                    Style = (Style)FindResource("MutedText"), TextWrapping = TextWrapping.Wrap
                }
            }
        };
        if (dialog.ShowDialog() != true) return;
        await ExecuteAsync("正在复制相机和模型…", async () =>
        {
            var (recipe, notices) = await _viewModel.CopyProductRecipeAsync(dialog.Value, separate.IsChecked == true);
            RefreshRecipes(recipe.Id);
            Feedback.Text = notices.Count == 0
                ? $"已创建并选中「{recipe.Name}」。点击「切换到选中配方」启用。"
                : $"已创建配方，有 {notices.Count} 条文件提示。{notices[0]} 详情见日志。";
        });
    }

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (RecipeList.SelectedItem is not ProductRecipe recipe) return;
        await ExecuteAsync("正在切换配方…", () => _viewModel.SwitchProductRecipeAsync(recipe));
        if (_viewModel.ActiveProductRecipe.Id == recipe.Id) DialogResult = true;
    }

    private async Task ExecuteAsync(string progress, Func<Task> operation)
    {
        _working = true;
        UpdateButtons();
        Feedback.Text = progress;
        try { await operation(); }
        catch (Exception ex)
        {
            AppLog.Error("产品配方操作失败", ex);
            Feedback.Text = ex.Message;
        }
        finally
        {
            _working = false;
            UpdateButtons();
        }
    }

    private void RecipeSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (FolderInfo != null)
        {
            string folder = (RecipeList.SelectedItem as ProductRecipe)?.ExportFolder ?? "";
            FolderInfo.Text = folder.Length == 0 ? "流程 CSV 与相对路径存图 · 公共目录"
                : $"流程 CSV 与相对路径存图 · 独立子目录 {folder}";
        }
        if (!_working && Feedback != null) Feedback.Text = "";
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        if (ApplyButton is null) return;
        RecipeList.IsEnabled = CopyButton.IsEnabled = CancelButton.IsEnabled = !_working;
        ApplyButton.IsEnabled = !_working && RecipeList.SelectedItem is ProductRecipe recipe
            && recipe.Id != _viewModel.ActiveProductRecipe.Id;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_working) e.Cancel = true;
        base.OnClosing(e);
    }
}
