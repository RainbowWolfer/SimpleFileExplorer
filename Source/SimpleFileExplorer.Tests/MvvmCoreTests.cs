using SimpleFileExplorer.Framework.Mvvm;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Framework.ViewModelServices;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class MvvmCoreTests {
	private sealed class SampleBindable : BindableBase {
		public string Title {
			get;
			set => SetProperty(ref field, value);
		} = string.Empty;

		public int BagCount {
			get => GetProperty(() => BagCount);
			set => SetProperty(() => BagCount, value);
		}

		public void NotifyMultiple() => RaisePropertiesChanged(nameof(Title), nameof(BagCount));
	}

	private sealed class SampleUserControlVm : UserControlViewModelBase {
		public int LoadedCalls { get; private set; }
		public int LoadedOnceCalls { get; private set; }

		protected override void Loaded() => LoadedCalls++;
		protected override void LoadedOnce() => LoadedOnceCalls++;
	}

	private sealed class SampleDialogVm : DialogViewModelOkCancel<string?> {
		public int InitializedCount { get; private set; }
		public bool ShouldPassValidation { get; set; } = true;
		public string? LastErrorMessage { get; private set; }
		public bool ConfirmedInvoked { get; private set; }

		protected override void OnInitialized() => InitializedCount++;

		protected override bool Validate(out string message) {
			if (ShouldPassValidation) {
				message = string.Empty;
				return true;
			}
			message = "Validation failed";
			return false;
		}

		protected override void ShowErrorDialog(string message) => LastErrorMessage = message;

		protected override bool OnConfirmed() {
			ConfirmedInvoked = true;
			return true;
		}
	}

	private sealed class MockDialogHost : IDialogHost {
		public Type? LastDialogType { get; private set; }
		public object? LastParameter { get; private set; }
		public bool NextOkResult { get; set; } = true;

		public bool ShowOKCancel<TDialog>(object parentViewModel, object? parameter = null, DialogOptions? options = null)
			where TDialog : FrameworkElement, new() {
			LastDialogType = typeof(TDialog);
			LastParameter = parameter;
			return NextOkResult;
		}

		public DialogResult ShowDialog<TDialog>(object parentViewModel, object? parameter = null, DialogOptions? options = null)
			where TDialog : FrameworkElement, new() {
			LastDialogType = typeof(TDialog);
			LastParameter = parameter;
			return new DialogResult(NextOkResult, null);
		}
	}

	[Fact]
	public void BindableBase_SetPropertyAndPropertyBag_NotifyOnlyOnChange() {
		SampleBindable target = new();
		List<string?> raised = [];
		target.PropertyChanged += (s, e) => raised.Add(e.PropertyName);

		target.Title = "Hello";
		target.Title = "Hello";
		target.BagCount = 42;
		target.BagCount = 42;
		target.NotifyMultiple();

		Assert.Equal("Hello", target.Title);
		Assert.Equal(42, target.BagCount);
		Assert.Equal([nameof(SampleBindable.Title), nameof(SampleBindable.BagCount), nameof(SampleBindable.Title), nameof(SampleBindable.BagCount)], raised);
	}

	[Fact]
	public void DelegateCommand_HandlesCanExecuteCoercionAndRaiseCanExecuteChanged() {
		int invoked = 0;
		bool allow = false;
		DelegateCommand plain = new(() => invoked++, () => allow, useCommandManager: false);

		int changedCount = 0;
		plain.CanExecuteChanged += (s, e) => changedCount++;

		Assert.False(plain.CanExecute(null));
		plain.Execute(null);
		Assert.Equal(0, invoked);

		allow = true;
		plain.RaiseCanExecuteChanged();
		Assert.Equal(1, changedCount);
		Assert.True(plain.CanExecute(null));
		plain.Execute(null);
		Assert.Equal(1, invoked);

		int receivedValue = -1;
		DelegateCommand<int> typed = new(v => receivedValue = v, v => v > 0, useCommandManager: false);
		Assert.False(typed.CanExecute(null));
		Assert.False(typed.CanExecute("not-an-int"));
		Assert.False(typed.CanExecute(0));
		Assert.True(typed.CanExecute(7));
		typed.Execute(7);
		Assert.Equal(7, receivedValue);

		string? receivedText = "initial";
		DelegateCommand<string?> nullableTyped = new(s => receivedText = s, useCommandManager: false);
		Assert.True(nullableTyped.CanExecute(null));
		nullableTyped.Execute(null);
		Assert.Null(receivedText);
	}

	[Fact]
	public void DialogViewModel_InitializesEvenWithNullParameter_AndHandlesValidationConfirmCancel() {
		SampleDialogVm vm = new();
		((ISupportParentViewModel)vm).ParentViewModel = new object();
		((ISupportParameter)vm).Parameter = null;

		Assert.Equal(1, vm.InitializedCount);
		Assert.Null(vm.Parameter);

		vm.InitializeDialogCommands();
		Assert.Equal(2, vm.DialogCommands.Count);

		vm.ShouldPassValidation = false;
		DialogCommandResult? failedResult = vm.HandleDialogCommand(vm.DialogCommands[0]);
		Assert.NotNull(failedResult);
		Assert.False(failedResult.CloseWindow);
		Assert.Null(failedResult.DialogResultFlag);
		Assert.Equal("Validation failed", vm.LastErrorMessage);
		Assert.False(vm.ConfirmedInvoked);

		vm.ShouldPassValidation = true;
		DialogCommandResult? okResult = vm.HandleDialogCommand(vm.DialogCommands[0]);
		Assert.NotNull(okResult);
		Assert.True(okResult.CloseWindow);
		Assert.True(okResult.DialogResultFlag);
		Assert.True(vm.ConfirmedInvoked);

		DialogCommandResult? cancelResult = vm.HandleDialogCommand(vm.DialogCommands[1]);
		Assert.NotNull(cancelResult);
		Assert.True(cancelResult.CloseWindow);
		Assert.False(cancelResult.DialogResultFlag);
	}

	[Fact]
	public void ViewHost_AttachesWeakViewAndFiresLoadedOnceStrictlyOnce() {
		Exception? staException = null;
		Thread thread = new(() => {
			try {
				SampleUserControlVm vm = new();
				Assert.Null(vm.GetUserControlService());

				UserControl control = new() { DataContext = vm };
				ViewHost.SetAttach(control, true);

				IUIObjectService<UserControl>? svc = vm.GetUserControlService();
				Assert.NotNull(svc);
				Assert.Same(control, svc.Object);

				control.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
				control.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
				Assert.Equal(2, vm.LoadedCalls);
				Assert.Equal(1, vm.LoadedOnceCalls);

				ViewHost.SetAttach(control, false);
				Assert.Null(vm.GetUserControlService());
			} catch (Exception ex) {
				staException = ex;
			}
		});
		thread.SetApartmentState(ApartmentState.STA);
		thread.Start();
		thread.Join();

		Assert.Null(staException);
	}

	[Fact]
	public async Task DispatcherServiceEx_CanBeAccessedFromBackgroundThreadWithoutVerifyAccessCrash() {
		bool executed = false;
		await Task.Run(async () => {
			SampleUserControlVm vm = new();
			await vm.DispatcherService.BeginInvoke(() => executed = true);
		});
		Assert.True(executed);
	}

	[Fact]
	public void DialogHost_InstanceOverride_InterceptsStronglyTypedCalls() {
		IDialogHost original = DialogHost.Instance;
		MockDialogHost mock = new() { NextOkResult = true };
		try {
			DialogHost.Instance = mock;
			bool ok = DialogHost.ShowOKCancel<UserControl>(new object(), "payload");
			Assert.True(ok);
			Assert.Equal(typeof(UserControl), mock.LastDialogType);
			Assert.Equal("payload", mock.LastParameter);
		} finally {
			DialogHost.Instance = original;
		}
	}
}
