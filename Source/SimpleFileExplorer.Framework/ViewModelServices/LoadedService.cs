using DevExpress.Mvvm.UI;
using System.Windows;
using System.Windows.Input;

namespace SimpleFileExplorer.Framework.ViewModelServices;

public class LoadedService : ServiceBase {

	public ICommand Command {
		get => (ICommand)GetValue(CommandProperty);
		set => SetValue(CommandProperty, value);
	}

	public static readonly DependencyProperty CommandProperty = DependencyProperty.Register(
		nameof(Command),
		typeof(ICommand),
		typeof(LoadedService),
		new PropertyMetadata(null)
	);


	public object CommandParameter {
		get => GetValue(CommandParameterProperty);
		set => SetValue(CommandParameterProperty, value);
	}

	public static readonly DependencyProperty CommandParameterProperty = DependencyProperty.Register(
		nameof(CommandParameter),
		typeof(object),
		typeof(LoadedService),
		new PropertyMetadata(null)
	);



	public bool OnlyOnce {
		get => (bool)GetValue(OnlyOnceProperty);
		set => SetValue(OnlyOnceProperty, value);
	}

	public static readonly DependencyProperty OnlyOnceProperty = DependencyProperty.Register(
		nameof(OnlyOnce),
		typeof(bool),
		typeof(LoadedService),
		new PropertyMetadata(false)
	);



	protected override void OnAttached() {
		base.OnAttached();
		AssociatedObject.Loaded += AssociatedObject_Loaded;
	}

	protected override void OnDetaching() {
		base.OnDetaching();
		AssociatedObject.Loaded -= AssociatedObject_Loaded;
	}


	private void AssociatedObject_Loaded(object sender, RoutedEventArgs e) {
		if (OnlyOnce) {
			AssociatedObject.Loaded -= AssociatedObject_Loaded;
		}
		if (Command != null) {
			object parameter = CommandParameter ?? AssociatedObject;
			if (Command.CanExecute(parameter)) {
				Command.Execute(parameter);
			}
		}
	}

}