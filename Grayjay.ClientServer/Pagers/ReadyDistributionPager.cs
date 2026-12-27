using Grayjay.Engine.Pagers;

using Logger = Grayjay.Desktop.POC.Logger;

namespace Grayjay.ClientServer.Pagers
{
    /// <summary>
    /// Takes one item from each pager in turn, with one item per page. Pagers that are still loading are skipped until they
    /// are ready, so a slow one doesn't hold up the others. A task can return null when it has no pager.
    /// </summary>
    public class ReadyDistributionPager<T> : IPager<T>
    {
        // Pages can be empty and requests can fail, so a few of those don't mean the end of a pager.
        private const int MAX_ATTEMPTS = 3;

        private class Source
        {
            public required Task<IPager<T>?> Task { get; init; }
            public Queue<T>? Items { get; set; }
            public int Failures { get; set; }
        }

        // The next one to take from is first.
        private readonly List<Source> _sources;
        private T[] _results;

        public string ID { get; set; } = Guid.NewGuid().ToString();

        public ReadyDistributionPager(IEnumerable<Task<IPager<T>?>> pagers)
        {
            _sources = pagers.Select(x => new Source { Task = x }).ToList();
            _results = TakeNext();
        }

        public T[] GetResults() => _results;
        public bool HasMorePages() => _sources.Count > 0;
        public void NextPage() => _results = TakeNext();

        private T[] TakeNext()
        {
            while (_sources.Count > 0)
            {
                var source = _sources.Find(x => x.Task.IsCompleted);
                if (source == null)
                {
                    Task.WhenAny(_sources.Select(x => x.Task)).Wait();
                    continue;
                }

                _sources.Remove(source);
                try
                {
                    if (TryTake(source, out var item))
                    {
                        source.Failures = 0;
                        if (source.Items!.Count > 0 || source.Task.Result!.HasMorePages())
                            _sources.Add(source);
                        return [item];
                    }
                }
                catch (Exception ex)
                {
                    Logger.e(nameof(ReadyDistributionPager<T>), "Failed to load a page: " + ex.Message, ex);
                    if (source.Task.IsCompletedSuccessfully && ++source.Failures < MAX_ATTEMPTS)
                        _sources.Add(source);
                }
            }
            return [];
        }

        private static bool TryTake(Source source, out T item)
        {
            var pager = source.Task.GetAwaiter().GetResult();
            if (pager == null)
            {
                item = default!;
                return false;
            }

            source.Items ??= new Queue<T>(pager.GetResults());
            for (var i = 0; i < MAX_ATTEMPTS && source.Items.Count == 0 && pager.HasMorePages(); i++)
            {
                pager.NextPage();
                source.Items = new Queue<T>(pager.GetResults());
            }
            return source.Items.TryDequeue(out item!);
        }
    }
}
