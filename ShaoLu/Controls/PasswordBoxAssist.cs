using System.Windows;
using System.Windows.Controls;

namespace ShaoLu.Controls
{
    /// <summary>让 WPF 的 PasswordBox 能双向绑定 ViewModel 里的口令属性（PasswordBox.Password 本身不是依赖属性）。</summary>
    public static class PasswordBoxAssist
    {
        public static readonly DependencyProperty BoundPasswordProperty =
            DependencyProperty.RegisterAttached("BoundPassword", typeof(string), typeof(PasswordBoxAssist),
                new FrameworkPropertyMetadata(string.Empty,
                    FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnBoundPasswordChanged));

        private static readonly DependencyProperty UpdatingProperty =
            DependencyProperty.RegisterAttached("Updating", typeof(bool), typeof(PasswordBoxAssist),
                new PropertyMetadata(false));

        public static string GetBoundPassword(DependencyObject d) => (string)d.GetValue(BoundPasswordProperty);

        public static void SetBoundPassword(DependencyObject d, string value) => d.SetValue(BoundPasswordProperty, value);

        private static void OnBoundPasswordChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not PasswordBox box) return;
            box.PasswordChanged -= OnPasswordChanged;
            if (!(bool)box.GetValue(UpdatingProperty))
                box.Password = e.NewValue as string ?? string.Empty;
            box.PasswordChanged += OnPasswordChanged;
        }

        private static void OnPasswordChanged(object sender, RoutedEventArgs e)
        {
            var box = (PasswordBox)sender;
            box.SetValue(UpdatingProperty, true);
            SetBoundPassword(box, box.Password);
            box.SetValue(UpdatingProperty, false);
        }
    }
}
