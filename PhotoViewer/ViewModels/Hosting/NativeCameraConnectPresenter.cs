using System;

namespace PhotoViewer.ViewModels.Hosting;

/// <summary>
/// 原生相机连接浮窗展示器接口。
/// 由平台壳层实现具体浮窗创建与展示逻辑，共享层只负责发起调用，不直接引用原生 UI 类型。
/// </summary>
public interface INativeCameraConnectPresenter
{
    /// <summary>展示相机连接浮窗；已打开时前置或恢复当前状态。</summary>
    void ShowCameraConnect();
}

/// <summary>
/// 原生相机连接浮窗静态门面。
/// 启动期由平台壳层经 <see cref="Initialize"/> 注入实现；未接入相机能力的平台保持未初始化。
/// </summary>
public static class NativeCameraConnectPresenter
{
    private static INativeCameraConnectPresenter? _impl;

    /// <summary>当前平台是否已接入原生相机连接浮窗。</summary>
    public static bool IsSupported => _impl is not null;

    /// <summary>注入平台壳层的相机连接浮窗展示实现。</summary>
    /// <param name="impl">浮窗展示器实现。</param>
    public static void Initialize(INativeCameraConnectPresenter impl)
    {
        _impl = impl ?? throw new ArgumentNullException(nameof(impl));
    }

    /// <summary>展示相机连接浮窗；未初始化时抛出异常以暴露接线遗漏。</summary>
    public static void Show()
    {
        INativeCameraConnectPresenter impl = _impl
            ?? throw new InvalidOperationException(
                "NativeCameraConnectPresenter 未初始化：请由平台壳层在启动时调用 NativeCameraConnectPresenter.Initialize。");
        impl.ShowCameraConnect();
    }
}
