/*
    Copyright (c) 2018 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): propagate provider failures to the requesting thread and bound the provider wait.
    Modified by OpenUninstall (2026): reject a missing provider batch instead of inventing an empty result.
*/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Runtime.ExceptionServices;

namespace UninstallTools.Factory
{
    internal sealed class ConcurrentApplicationFactory : IDisposable
    {
        private ListGenerationProgress.ListGenerationCallback _callback;

        private volatile bool _cancelled;
        private ExceptionDispatchInfo _failure;
        private ListGenerationProgress _parentProgress;

        private readonly Thread _thread;
        private ListGenerationProgress _threadLastReport;

        private List<ApplicationUninstallerEntry> _threadResults;

        public ConcurrentApplicationFactory(
            Func<ListGenerationProgress.ListGenerationCallback, List<ApplicationUninstallerEntry>> factoryMethod)
        {
            _thread = new Thread(() =>
            {
                try
                {
                    _threadResults = factoryMethod(ProgressCallback);
                }
                catch (OperationCanceledException)
                {
                    _cancelled = true;
                }
                catch (Exception ex)
                {
                    _failure = ExceptionDispatchInfo.Capture(ex);
                }
            });
            _thread.IsBackground = true;
            _thread.Name = "ConcurrentGetUninstallerEntries";
            _thread.Priority = ThreadPriority.Normal;
        }

        public void Dispose()
        {
            _cancelled = true;
        }

        private void ProgressCallback(ListGenerationProgress report)
        {
            if (_cancelled) throw new OperationCanceledException();

            lock (_thread)
            {
                if (_parentProgress == null)
                {
                    _threadLastReport = report;
                }
                else
                {
                    _parentProgress.Inner = report;
                    _callback.Invoke(_parentProgress);
                }
            }
        }

        public void Start()
        {
            _thread.Start();
        }

        public List<ApplicationUninstallerEntry> GetResults(ListGenerationProgress.ListGenerationCallback callback,
            ListGenerationProgress parentProgress)
        {
            if (parentProgress == null) throw new ArgumentNullException(nameof(parentProgress));
            if (callback == null) throw new ArgumentNullException(nameof(callback));
            Debug.Assert(_thread != null);

            if (_thread.IsAlive)
            {
                lock (_thread)
                {
                    _parentProgress = parentProgress;

                    if (_threadLastReport != null)
                    {
                        _parentProgress.Inner = _threadLastReport;
                        callback.Invoke(_parentProgress);
                    }

                    _callback = callback;
                }
            }
            if (!_thread.Join(TimeSpan.FromMinutes(2)))
            {
                _cancelled = true;
                throw new TimeoutException("Timed out waiting for application providers.");
            }
            _failure?.Throw();
            if (_cancelled)
                throw new OperationCanceledException();

            return _threadResults ?? throw new InvalidOperationException("Application providers returned no inventory.");
        }
    }
}
