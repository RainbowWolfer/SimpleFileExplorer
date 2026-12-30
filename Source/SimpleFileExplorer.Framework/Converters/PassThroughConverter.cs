using System;
using System.Globalization;
using System.Windows.Data;

namespace SimpleFileExplorer.Framework.Converters;

public class PassThroughConverter : IValueConverter {
	public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value;

	public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value;
}