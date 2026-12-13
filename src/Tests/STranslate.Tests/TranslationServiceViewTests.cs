using STranslate.Plugin;
using STranslate.ViewModels;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows.Threading;

namespace STranslate.Tests;

[Collection("WPF UI")]
public class TranslationServiceViewTests
{
    private static Service Create(string id, ExecutionMode mode = ExecutionMode.Automatic, bool enabled = true) =>
        new() { ServiceID = id, MetaData = new() { PluginID = "test" }, IsEnabled = enabled, Options = new() { ExecMode = mode } };

    [Fact]
    public void ViewsPartitionEnabledServicesWithoutRefreshingUnchangedRows()
    {
        WpfUiCollection.Run(() =>
        {
            var manual = Create("manual", ExecutionMode.Manual);
            var pinned = Create("pin", ExecutionMode.Pinned);
            var disabled = Create("off", ExecutionMode.Pinned, false);
            ObservableCollection<Service> source = [Create("a"), manual, pinned, disabled, Create("b")];
            using var views = new TranslationServiceViews(source);
            var rows = views.Results;
            var buttons = views.Pinned;
            var actions = new List<NotifyCollectionChangedAction>();
            ((INotifyCollectionChanged)rows).CollectionChanged += (_, args) => actions.Add(args.Action);
            ((INotifyCollectionChanged)buttons).CollectionChanged += (_, args) => actions.Add(args.Action);
            void Check(string results, string pins)
            {
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal(results, string.Join(",", rows.Select(s => s.ServiceID)));
                Assert.Equal(pins, string.Join(",", buttons.Select(s => s.ServiceID)));
                Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, actions);
            }

            Check("a,manual,b", "pin");
            manual.Options!.ExecMode = ExecutionMode.Automatic;
            manual.Options.AutoBackTranslation = true;
            disabled.Options!.TemporaryDisplay = true;
            Check("a,manual,b", "pin");
            Assert.Empty(actions);
            disabled.IsEnabled = true;
            Check("a,manual,off,b", "pin");
            disabled.Options.TemporaryDisplay = false;
            Check("a,manual,b", "pin,off");
            pinned.Options!.TemporaryDisplay = true;
            Check("a,manual,pin,b", "off");
            pinned.Options.TemporaryDisplay = false;
            Check("a,manual,b", "pin,off");
            manual.Options.ExecMode = ExecutionMode.Pinned;
            Check("a,b", "manual,pin,off");
            var old = manual.Options;
            manual.Options = new() { ExecMode = ExecutionMode.Manual };
            Check("a,manual,b", "pin,off");
            old.TemporaryDisplay = true;
            manual.IsEnabled = false;
            Check("a,b", "pin,off");
            manual.IsEnabled = true;
            Check("a,manual,b", "pin,off");
            Assert.Same(rows, views.Results);
            Assert.Same(buttons, views.Pinned);
        });
    }

    [Fact]
    public void RapidChangesAndSortingBeforeDispatcherIdleUseTheFinalState()
    {
        WpfUiCollection.Run(() =>
        {
            var first = Create("one", ExecutionMode.Pinned);
            var second = Create("two", enabled: false);
            var third = Create("three", ExecutionMode.Manual);
            ObservableCollection<Service> source = [first, second, third];
            using var views = new TranslationServiceViews(source);
            var rows = views.Results;
            var buttons = views.Pinned;

            second.IsEnabled = true;
            first.Options!.TemporaryDisplay = true;
            third.Options!.ExecMode = ExecutionMode.Pinned;
            source.Move(0, 2);
            third.IsEnabled = false;
            third.IsEnabled = true;
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal([second, first], rows);
            Assert.Same(third, Assert.Single(buttons));

            first.Options.TemporaryDisplay = false;
            second.Options = new() { ExecMode = ExecutionMode.Pinned };
            source.Move(2, 0);
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Empty(rows);
            Assert.Equal([first, second, third], buttons);
        });
    }

    [Fact]
    public void DisposedViewsIgnorePendingChangesAndNewServices()
    {
        WpfUiCollection.Run(() =>
        {
            var item = Create("a");
            ObservableCollection<Service> source = [item, Create("b", ExecutionMode.Pinned)];
            var views = new TranslationServiceViews(source);
            var worker = new Thread(() => item.Options!.ExecMode = ExecutionMode.Pinned);
            worker.Start();
            worker.Join();
            views.Dispose();
            source.Add(Create("new"));
            item.IsEnabled = false;
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Empty(views.Results);
            Assert.Empty(views.Pinned);
        });
    }

    [Fact]
    public void BothViewsFollowSourceOrderAndRemoveStaleInstances()
    {
        WpfUiCollection.Run(() =>
        {
            var old = Create("a");
            var off = Create("off", enabled: false);
            var pin = Create("pin", ExecutionMode.Pinned);
            ObservableCollection<Service> source = [old, pin, off, Create("b"), Create("pin2", ExecutionMode.Pinned)];
            using var views = new TranslationServiceViews(source);
            var rows = views.Results;
            var buttons = views.Pinned;
            var changes = new List<NotifyCollectionChangedAction>();
            ((INotifyCollectionChanged)rows).CollectionChanged += (_, args) => changes.Add(args.Action);
            ((INotifyCollectionChanged)buttons).CollectionChanged += (_, args) => changes.Add(args.Action);
            void Check()
            {
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal(source.Where(s => s.IsEnabled && s.Options!.ExecMode != ExecutionMode.Pinned), rows);
                Assert.Equal(source.Where(s => s.IsEnabled && s.Options!.ExecMode == ExecutionMode.Pinned), buttons);
            }

            source.Move(0, 4);
            Check();
            source.Move(0, 3);
            Check();
            Assert.Equal([NotifyCollectionChangedAction.Move, NotifyCollectionChangedAction.Move], changes);
            off.IsEnabled = true;
            Check();
            source.Insert(1, Create("added", ExecutionMode.Pinned));
            Check();
            var next = Create("a");
            source[source.IndexOf(old)] = next;
            Check();
            Assert.Same(next, rows.Last());
            old.IsEnabled = false;
            source.Remove(pin);
            pin.Options!.TemporaryDisplay = true;
            Check();
            Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, changes);
            source.Clear();
            Check();
            source.Add(old);
            old.IsEnabled = true;
            Check();
        });
    }
}
