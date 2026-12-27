using System.ComponentModel;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;

namespace PhotoViewer.ViewModels;

/// <summary>观察单层属性。由调用方提供静态 getter，裁剪后无需按名称反射查找成员。</summary>
internal static class PropertyObservation
{
    public static IObservable<TValue> ObserveProperty<TSource, TValue>(
        this TSource source, string propertyName, Func<TSource, TValue> getter)
        where TSource : INotifyPropertyChanged
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrEmpty(propertyName);
        ArgumentNullException.ThrowIfNull(getter);

        // 先挂接再推初值，避免下游在首次回调中修改属性时丢失通知。
        return Observable.Create<Unit>(observer =>
        {
            void Changed(object? sender, PropertyChangedEventArgs args)
            {
                if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName == propertyName)
                    observer.OnNext(Unit.Default);
            }

            source.PropertyChanged += Changed;
            try
            {
                observer.OnNext(Unit.Default);
            }
            catch
            {
                source.PropertyChanged -= Changed;
                throw;
            }

            return Disposable.Create(() => source.PropertyChanged -= Changed);
        })
        .Synchronize()
        .Select(_ => getter(source))
        .DistinctUntilChanged();
    }

    public static IObservable<(T1, T2)> ObserveProperties<TSource, T1, T2>(
        this TSource source,
        string propertyName1, Func<TSource, T1> getter1,
        string propertyName2, Func<TSource, T2> getter2)
        where TSource : INotifyPropertyChanged
        => source.ObserveProperty(propertyName1, getter1)
            .CombineLatest(source.ObserveProperty(propertyName2, getter2), static (a, b) => (a, b));
}
