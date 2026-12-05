using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using Wpf.Ui.Controls; // <-- ДОБАВЛЕНО: Пространство имен для FluentWindow
using YuiAssistant.UI.ViewModels;

namespace YuiAssistant.UI;

// <-- ИЗМЕНЕНО: Базовый класс изменен с Window на FluentWindow, чтобы соответствовать XAML
public partial class MainWindow : FluentWindow
{
    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Предотвращаем полное закрытие приложения, вместо этого скрываем окно
        e.Cancel = true;
        Hide();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);

        // Позволяет перетаскивать окно за любую область, где срабатывает это событие.
        // Примечание: WPF-UI автоматически обрабатывает перетаскивание за заголовок, 
        // если ExtendsContentIntoTitleBar="True", но этот метод полезен для кастомных зон.
        DragMove();
    }
}