using System.Globalization;
using Avalonia.Data.Converters;
using VRCFaceTracking.Core.Models;

namespace VRCFaceTracking.Helpers;

public sealed class InstallStateTextConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is InstallState s
            ? s switch
            {
                InstallState.NotInstalled => "未安裝",
                InstallState.Installed => "已安裝",
                InstallState.Outdated => "有可用更新",
                _ => "等待重新啟動"
            }
            : value?.ToString();

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotImplementedException();
}
