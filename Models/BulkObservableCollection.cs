using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Windows.Threading;
using System.Threading.Tasks;

namespace Rashidi.Accountant.Windows.Models
{
    /// <summary>
    /// Replaces a large data set with one Reset notification instead of one notification
    /// per item. This keeps WPF CollectionView/DataGrid from re-sorting and re-filtering
    /// the entire list thousands of times during a refresh.
    /// Must be called on the collection's owning UI thread.
    /// </summary>
    public sealed class BulkObservableCollection<T> : ObservableCollection<T>
    {
        private readonly Dispatcher _ownerDispatcher;
        private int _replaceGeneration;

        public BulkObservableCollection()
        {
            _ownerDispatcher = Dispatcher.CurrentDispatcher;
        }

        public void ReplaceAll(IEnumerable<T> items)
        {
            // Materialize the incoming sequence before crossing threads so an iterator
            // over a mutable source is never enumerated by the WPF dispatcher.
            var snapshot = items == null ? new List<T>() : items.ToList();
            var generation = System.Threading.Interlocked.Increment(ref _replaceGeneration);
            if (_ownerDispatcher == null || _ownerDispatcher.CheckAccess())
            {
                ReplaceAllOnOwnerThread(snapshot);
                return;
            }
            if (_ownerDispatcher.HasShutdownStarted || _ownerDispatcher.HasShutdownFinished) return;
            try
            {
                // BeginInvoke avoids a worker/UI lock inversion deadlock. A shutdown race is
                // benign: the pending refresh is abandoned because its owning view is closing.
                _ownerDispatcher.BeginInvoke(DispatcherPriority.DataBind,
                    new Action(() =>
                    {
                        if (!_ownerDispatcher.HasShutdownStarted && !_ownerDispatcher.HasShutdownFinished &&
                            generation == System.Threading.Volatile.Read(ref _replaceGeneration))
                            ReplaceAllOnOwnerThread(snapshot);
                    }));
            }
            catch (InvalidOperationException dispatchError) { System.Diagnostics.Trace.TraceInformation("Bulk collection update skipped because Dispatcher is shutting down: " + dispatchError.Message); }
            catch (TaskCanceledException dispatchError) { System.Diagnostics.Trace.TraceInformation("Bulk collection update cancelled during Dispatcher shutdown: " + dispatchError.Message); }
        }

        private void ReplaceAllOnOwnerThread(IList<T> items)
        {
            CheckReentrancy();
            Items.Clear();
            if (items != null)
            {
                foreach (var item in items) Items.Add(item);
            }
            OnPropertyChanged(new PropertyChangedEventArgs("Count"));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }
}
