using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Vidyano.Commands;
using Vidyano.Common;
using Vidyano.ViewModel.Actions;

namespace Vidyano.ViewModel
{
    [DebuggerDisplay("Query {Name}")]
    public class Query : ViewModelBase, IReadOnlyList<QueryResultItem>, INotifyCollectionChanged
    {
        private readonly ObservableCollection<QueryResultItem> _SelectedItems = new ObservableCollection<QueryResultItem>();
        private readonly SortedDictionary<int, QueryResultItem> items = new SortedDictionary<int, QueryResultItem>();
        private int maxKey = -1; // Highest populated index in items, so Count stays O(1).
        private readonly List<int> queriedPages = new List<int>();
        private QueryColumn[] _Columns;
        private Dictionary<string, QueryColumn> columnsByName;
        private bool _AllSelected;
        private bool _HasSearched;
        private bool _HasSelectedItems;
        private bool _HasTextSearch;
        private int _TotalItems;
        private NotificationType? notificationType;
        private CancellationTokenSource searchCancellationTokenSource;
        private Task<bool> searchingTask;
        private PersistentObjectTabQuery[] semanticZoomTabs;

        internal Query(Client client, JObject model, PersistentObject parent = null, bool asLookup = false)
            : base(client, model)
        {
            Parent = parent;
            AsLookup = asLookup;

            var po = (JObject)model["persistentObject"];
            if (po != null)
                PersistentObject = client.Hooks.OnConstruct(client, po);

            if (model.TryGetValue("columns", out var columnsToken))
            {
                var columns = (JArray)columnsToken;
                Columns = columns.Select(jCol => new QueryColumn((JObject)jCol, this)).ToArray();
            }
            else
                Columns = Array.Empty<QueryColumn>();

            if (model.TryGetValue("actions", out var actionsToken))
            {
                var actions = ActionBase.GetActions(client, actionsToken, parent, this);
                CanFilter = actions.Any(a => a.Name == "Filter");

                Actions = actions.Where(a => !a.IsPinned).OfType<QueryAction>().ToArray();
                PinnedActions = actions.Where(a => a.IsPinned).OfType<QueryAction>().ToArray();
            }
            else
                PinnedActions = Actions = Array.Empty<QueryAction>();

            // Like the web client (query.ts), a query the server marks disableBulkEdit bulk-edits one row at a time;
            // any other query keeps the server's BulkEdit selection rule.
            if ((bool?)model["disableBulkEdit"] == true && GetAction("BulkEdit") is QueryAction bulkEdit)
            {
                bulkEdit.SelectionRule = ExpressionParser.Get("=1");
                bulkEdit.Invalidate(0);
            }

            var result = (JObject)model["result"];
            if (result != null)
            {
                SetResult(result);
                model.Remove("result");
            }

            if (model["isZoomedIn"] == null)
                IsZoomedIn = true;

            SelectedItems.CollectionChanged += SelectedItems_CollectionChanged;
            HasTextSearch = !string.IsNullOrEmpty(TextSearch);
            HasNotification = !string.IsNullOrWhiteSpace(Notification);

            client.Hooks.OnConstruct(this);
        }

        public string Id => GetProperty<string>();

        public string Name => GetProperty<string>();

        public bool AutoQuery => GetProperty<bool>();

        public bool CanRead => GetProperty<bool>();

        public bool IsHidden => GetProperty<bool>();

        public string Label
        {
            get => GetProperty<string>();
            set => SetProperty(value);
        }

        public bool AsLookup { get; }

        public string Notification
        {
            get => GetProperty<string>();
            private set
            {
                if (SetProperty(value))
                    HasNotification = !string.IsNullOrWhiteSpace(value);
            }
        }

        public NotificationType NotificationType
        {
            get => notificationType ??= (NotificationType)Enum.Parse(typeof(NotificationType), GetProperty<string>());
            private set
            {
                // Cache before SetProperty: PropertyChanged fires synchronously and a handler
                // reading this property during the notification must see the new value.
                notificationType = value;
                SetProperty(value.ToString());
            }
        }

        public bool HasNotification
        {
            get => GetProperty<bool>();
            private set => SetProperty(value);
        }

        public int Offset => GetProperty<int>();

        public string SortOptions
        {
            get => GetProperty<string>();
            internal set => SetProperty(value);
        }

        public string TextSearch
        {
            get => GetProperty<string>();
            private set
            {
                if (SetProperty(value))
                {
                    HasTextSearch = !string.IsNullOrEmpty(value);
                    PendingSemanticZoomTabsRefresh = true;
                }
            }
        }

        public bool CanFilter { get; private set; }

        // Settable so a query can be reparented after construction, mirroring the web client's
        // `query.parent = this.parent`. The AddReference flow needs this: the picker query returned inside a
        // "Vidyano.AddReference" wrapper PO is parented to that wrapper, but its rows must load against — and
        // the add must post — the PO the originating action ran on, so the caller reparents it before use.
        // (SemanticZoom reparents internally for the same reason.)
        public PersistentObject Parent { get; set; }

        public PersistentObject PersistentObject { get; }

        internal Query SemanticZoomOwner { get; private set; }

        public bool IsSemanticZoomQuery => SemanticZoomOwner != null;

        internal int? PageSize
        {
            get => GetProperty<int?>();
            private set => SetProperty(value);
        }

        private int Skip
        {
            get => GetProperty<int>();
            set => SetProperty(value);
        }

        private int? Top
        {
            get => GetProperty<int>();
            set => SetProperty(value);
        }

        public int TotalItems
        {
            get => _TotalItems;
            private set => SetProperty(ref _TotalItems, value);
        }

        public bool HasSearched
        {
            get => _HasSearched;
            private set => SetProperty(ref _HasSearched, value);
        }

        public bool HasTextSearch
        {
            get => _HasTextSearch;
            private set => SetProperty(ref _HasTextSearch, value);
        }

        public bool HasSelectedItems
        {
            get => _HasSelectedItems;
            private set => SetProperty(ref _HasSelectedItems, value);
        }

        public QueryColumn[] Columns
        {
            get => _Columns;
            private set
            {
                // First-wins on duplicate names, matching the FirstOrDefault semantics this map replaces.
                var map = new Dictionary<string, QueryColumn>();
                if (value != null)
                {
                    foreach (var column in value)
                    {
                        var name = column.Name;
                        if (name != null && !map.ContainsKey(name))
                            map[name] = column;
                    }
                }

                // Assign before SetProperty: PropertyChanged fires synchronously, and a handler reading
                // cells during the notification must never see the new columns paired with the stale map.
                columnsByName = map;

                SetProperty(ref _Columns, value);
            }
        }

        internal QueryColumn GetColumn(string name)
        {
            if (name == null)
                return null;

            columnsByName.TryGetValue(name, out var column);
            return column;
        }

        public QueryAction[] Actions { get; }

        public QueryAction[] PinnedActions { get; }

        public bool HasActions
        {
            get { return Actions != null && Actions.Length > 0 && Actions.Any(a => a.IsVisible) || PinnedActions != null && PinnedActions.Length > 0 && PinnedActions.Any(a => a.IsVisible); }
        }

        public ObservableCollection<QueryResultItem> SelectedItems => _SelectedItems;

        /// <summary>When <c>true</c>, an executed action operates on <em>every</em> row the query matches
        /// server-side (after the current filters/search), not just the loaded rows: the server re-runs the
        /// full query and ignores client paging. Serialized as <c>allSelected</c> on the query object in the
        /// ExecuteAction request.
        /// <para>Inverse ("all except …") selection is expressed positionally rather than with a second flag:
        /// when <see cref="AllSelected"/> is set, the server reinterprets <see cref="SelectedItems"/> as the
        /// <em>exclusion</em> set (matched by id). So an empty <see cref="SelectedItems"/> means "all", and
        /// adding rows means "all except those". Cleared on a fresh search/refresh, like the selection.</para></summary>
        public bool AllSelected
        {
            get => _AllSelected;
            set
            {
                if (SetProperty(ref _AllSelected, value))
                    InvalidateActions();
            }
        }

        /// <summary>Replaces the current selection in one batch: clears <see cref="SelectedItems"/>, adds
        /// <paramref name="items"/> (nulls skipped), and sets <see cref="AllSelected"/> — atomically. The
        /// per-item <see cref="SelectedItems"/> change notifications still fire for external observers, but
        /// the query's own action re-evaluation runs once at the end rather than once per mutation, so a
        /// selection-gated action's CanExecute is computed against the final state and never a transient
        /// (e.g. exclusion rows added while <see cref="AllSelected"/> is not yet set).</summary>
        public void SetSelection(IEnumerable<QueryResultItem> items, bool allSelected)
        {
            if (items == null)
                throw new ArgumentNullException(nameof(items));

            // Materialize before touching SelectedItems: a deferred sequence that throws mid-enumeration
            // must fail before any mutation, so the selection is never left half-applied.
            var itemList = new List<QueryResultItem>();
            foreach (var item in items)
                if (item != null)
                    itemList.Add(item);

            SelectedItems.CollectionChanged -= SelectedItems_CollectionChanged;
            try
            {
                SelectedItems.Clear();
                foreach (var item in itemList)
                    SelectedItems.Add(item);
                _AllSelected = allSelected;
                OnPropertyChanged(nameof(AllSelected));
            }
            finally
            {
                SelectedItems.CollectionChanged += SelectedItems_CollectionChanged;
                InvalidateActions();
            }
        }

        public bool IsZoomedIn
        {
            get => GetProperty<bool>();
            set => SetProperty(value);
        }

        /// <summary>Free-form tag round-tripped with this Query. The server can post any JSON value
        /// (string, number, bool, object, array); callers receive the deserialized payload —
        /// primitives as their CLR type, objects/arrays as <c>JObject</c>/<c>JArray</c>.</summary>
        public object Tag => GetProperty<object>();

        /// <summary>Free-form metadata bag round-tripped with this Query. Used by server-side handlers
        /// to attach domain-specific markers. May be <c>null</c> when the server emits none.</summary>
        public IReadOnlyDictionary<string, string> Metadata => GetProperty<Dictionary<string, string>>();

        /// <summary>Navigation hints attached by the server (e.g. preferred target view).
        /// May be <c>null</c> when the server emits none.</summary>
        public IReadOnlyDictionary<string, string> NavigationHints => GetProperty<Dictionary<string, string>>();

        /// <summary>
        /// Gets or sets the column overrides to apply when executing the query.
        /// </summary>
        public ColumnOverride[] ColumnOverrides { get; set; }

        internal bool PendingSemanticZoomTabsRefresh { get; set; }

        #region Private Methods

        internal virtual void SelectedItems_CollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            InvalidateActions();
        }

        // Re-evaluates every action's selection-gated CanExecute and the HasSelectedItems flag. Shared by
        // the SelectedItems collection-changed handler and the AllSelected setter, since both change the
        // effective selection an action would operate on.
        private void InvalidateActions()
        {
            var count = EffectiveSelectionCount;
            Actions.Run(a => a.Invalidate(count));
            PinnedActions.Run(a => a.Invalidate(count));
            HasSelectedItems = AllSelected || SelectedItems.Count > 0;
        }

        // The count fed to an action's SelectionRule. With server-side select-all the explicit SelectedItems
        // list is empty (pure "all") or holds only the exclusion set (inverse), so a selection-gated action
        // like Delete must see the number of rows it will actually touch — TotalItems minus the exclusions —
        // not the literal SelectedItems.Count. Falls back to the literal count when AllSelected is off.
        private int EffectiveSelectionCount =>
            AllSelected ? Math.Max(0, TotalItems - SelectedItems.Count) : SelectedItems.Count;

        private async Task<bool> SearchAsync(bool resetItems = false)
        {
            searchCancellationTokenSource?.Cancel();

            var cts = new CancellationTokenSource();
            searchCancellationTokenSource = cts;
            var token = cts.Token;

            try
            {
                if (resetItems)
                {
                    Skip = 0;
                    Top = PageSize;
                    items.Clear();
                    maxKey = -1;
                    queriedPages.Clear();
                    AllSelected = false;
                    SelectedItems.Clear();
                    CollectionChanged(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
                }

                var result = await Client.ExecuteQueryAsync(this, Parent, null, AsLookup, ColumnOverrides).ConfigureAwait(false);
                if (!token.IsCancellationRequested)
                {
                    SetResult(result);

                    if (resetItems)
                        CollectionChanged(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));

                    return true;
                }
            }
            catch (Exception ex)
            {
                SetNotification(ex.Message);
            }
            finally
            {
                // Only clear our own CTS; a finishing older search must not clobber a newer search's.
                Interlocked.CompareExchange(ref searchCancellationTokenSource, null, cts);
            }

            return false;
        }

        internal virtual void SetResult(JObject result)
        {
            if (result.TryGetValue("columns", out var columnsToken))
            {
                var columns = (JArray)columnsToken;
                Columns = columns.Select(jCol =>
                {
                    var column = new QueryColumn((JObject)jCol, this);
                    var name = column.Name;
                    // columnsByName still holds the previous columns here; the new array is only
                    // assigned (and the map rebuilt) after this Select completes.
                    var sourceColumn = GetColumn(name);
                    if (sourceColumn != null)
                    {
                        column.Includes = sourceColumn.Includes;
                        column.Excludes = sourceColumn.Excludes;
                    }
                    return column;
                }).ToArray();
            }
            else
                Columns = Array.Empty<QueryColumn>();

            TotalItems = (int?)result["totalItems"] ?? 0;
            PageSize = (int?)result["pageSize"] ?? 0;
            HasSearched = true;

            var items = Array.Empty<QueryResultItem>();
            if (result.TryGetValue("items", out var itemsToken))
                items = itemsToken.Select(jItem => new QueryResultItem((JObject)jItem, this)).ToArray();

            if (items.Length > 0)
            {
                var startIndex = (int?)result["skip"] ?? 0;
                for (var i = 0; i < items.Length; i++)
                {
                    this.items[startIndex + i] = items[i];
                    try
                    {
                        CollectionChanged(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, items[i]));
                    }
                    catch {}
                }

                maxKey = Math.Max(maxKey, startIndex + items.Length - 1);

                if (PageSize > 0)
                    queriedPages.AddRange(Enumerable.Range(startIndex / PageSize.Value, Math.Max(1, items.Length / PageSize.Value)));
            }

            // A new result changes TotalItems. When server-side select-all is active the effective selection
            // count (TotalItems minus exclusions) changes with it, so re-evaluate selection-gated actions —
            // a load that arrives after AllSelected was set would otherwise leave CanExecute stale.
            if (AllSelected)
                InvalidateActions();

            // Like the web client (query.ts #setResult), every result carries the query's notification: a server
            // notification (e.g. added in QueryExecuted) is shown, and a result without one clears an earlier one.
            var notification = (string)result["notification"];
            if (notification != null || Notification != null)
                SetNotification(notification, ParseNotificationType(result["notificationType"]));
        }

        internal static NotificationType ParseNotificationType(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null)
                return NotificationType.Error;

            if (token.Type == JTokenType.Integer)
                return (NotificationType)(int)token;

            return Enum.TryParse<NotificationType>((string)token, true, out var type) ? type : NotificationType.Error;
        }

        #endregion

        #region Internal Methods

        internal async Task InvokeOpenItem(QueryResultItem item)
        {
            var e = new OpenQueryItemEventArgs(item);
            OpenItem(this, e);
            if (!e.Cancel)
            {
                string err = null;
                try
                {
                    await new Navigate().Execute(item.Load(throwExceptions: true)).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    err = ex.Message;
                }

                if (!string.IsNullOrEmpty(err))
                    await Client.Hooks.ShowNotification(err, NotificationType.Error).ConfigureAwait(false);
            }
        }

        #endregion

        #region Public Methods

        public ActionBase GetAction(string name)
        {
            return Actions.FirstOrDefault(a => a.definition.Name == name) ?? PinnedActions.FirstOrDefault(a => a.definition.Name == name);
        }

        public async Task<QueryResultItem[]> GetItemsAsync(int skip, int top)
        {
            if (searchingTask != null)
                await searchingTask.ConfigureAwait(false);

            bool gotItems;

            if (PageSize.HasValue)
            {
                if (PageSize != 0)
                {
                    var pageSize = PageSize.Value;

                    var startPage = (int)Math.Floor((double)skip / pageSize);
                    var endPage = (int)Math.Floor(((double)skip + top - 1) / pageSize);

                    while (startPage < endPage && queriedPages.Contains(startPage))
                        startPage++;
                    while (endPage > startPage && queriedPages.Contains(endPage))
                        endPage--;

                    if (startPage != endPage || !queriedPages.Contains(startPage))
                    {
                        Skip = startPage * pageSize;
                        Top = (endPage - startPage + 1) * pageSize;

                        var st = searchingTask = SearchAsync();
                        gotItems = await st.ConfigureAwait(false);
                        searchingTask = null;
                    }
                    else
                        gotItems = true;
                }
                else
                    gotItems = true; // NOTE: PageSize 0 will always have all items
            }
            else
                gotItems = await SearchAsync().ConfigureAwait(false);

            return gotItems ? this.Skip(skip).Take(top == 0 ? TotalItems - skip : top).ToArray() : Array.Empty<QueryResultItem>();
        }

        public virtual async Task RefreshQueryAsync()
        {
            await SearchAsync(true).ConfigureAwait(false);
        }

        /// <summary>Refreshes like <see cref="RefreshQueryAsync()"/>, which clears the selection; with
        /// <paramref name="keepSelection"/> the selection survives, as the web client's <c>search({ keepSelection })</c>
        /// does for an action marked <see cref="ActionBase.KeepSelectionOnRefresh"/>: <see cref="AllSelected"/> is
        /// restored with whichever of its exclusions are still loaded, and explicitly selected rows are re-selected by
        /// id only when every one of them is still there.</summary>
        public async Task RefreshQueryAsync(bool keepSelection)
        {
            var allSelected = AllSelected;
            var selectedIds = keepSelection ? SelectedItems.Select(i => i.Id).ToArray() : Array.Empty<string>();

            await RefreshQueryAsync().ConfigureAwait(false);
            if (!keepSelection || (!allSelected && selectedIds.Length == 0))
                return;

            var reselected = selectedIds.Select(id => items.Values.FirstOrDefault(i => i.Id == id)).Where(i => i != null).ToArray();
            if (allSelected)
                SetSelection(reselected, allSelected: true);
            else if (reselected.Length == selectedIds.Length)
                SetSelection(reselected, allSelected: false);
        }

        public virtual async Task SearchTextAsync(string text)
        {
            TextSearch = !string.IsNullOrEmpty(text) ? text : null;
            await SearchAsync(true).ConfigureAwait(false);
        }

        /// <summary>Creates a fresh copy of this query — same definition, parent, search text and sort, but none of
        /// the loaded rows, selection or notification — mirroring the web client's <c>query.clone(asLookup)</c>.
        /// With <paramref name="asLookup"/> the copy searches as a lookup (<c>asLookup</c> on ExecuteQuery), which is
        /// how the web client opens the built-in AddReference picker over a detail query.</summary>
        public Query Clone(bool asLookup = false)
        {
            var model = (JObject)Model.DeepClone();
            model.Remove("notification"); // the constructor derives HasNotification from it

            var clone = Client.Hooks.OnConstruct(Client, model, Parent, asLookup);
            clone.ColumnOverrides = ColumnOverrides;
            return clone;
        }

        public void SetNotification(string notification, NotificationType notificationType = NotificationType.Error)
        {
            NotificationType = notificationType;
            Notification = notification;

            NotificationChanged(this, new NotificationChangedEventArgs(notification, notificationType));
        }

        #endregion

        #region Internal Methods

        internal async Task<PersistentObjectTabQuery[]> GetSemanticZoomTabs()
        {
            if (semanticZoomTabs == null || PendingSemanticZoomTabsRefresh)
            {
                var po = await Client.ExecuteActionAsync("QueryFilter.SemanticZoom", Parent, this).ConfigureAwait(false);
                if (po != null)
                {
                    po.Queries.Run(q =>
                    {
                        q.Value.Parent = Parent;
                        q.Value.SemanticZoomOwner = this;
                    });
                    PendingSemanticZoomTabsRefresh = false;
                    semanticZoomTabs = po.Tabs.OfType<PersistentObjectTabQuery>().ToArray();
                }
            }

            return semanticZoomTabs;
        }

        #endregion

        #region IEnumerable<QueryResultItem>

        IEnumerator<QueryResultItem> IEnumerable<QueryResultItem>.GetEnumerator()
        {
            if (!HasSearched && AutoQuery && Count == 0 && searchCancellationTokenSource == null)
                SearchAsync(true).ContinueWith(_ => this.OnPropertyChanged(string.Empty));

            var count = Count;
            for (var i = 0; i < count; i++)
            {
                yield return items.TryGetValue(i, out var item) ? item : null;
            }
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return ((IEnumerable<QueryResultItem>)this).GetEnumerator();
        }

        #endregion

        #region Service Serialization

        protected override string[] GetServiceProperties()
        {
            return new[] { "id", "name", "label", "pageSize", "skip", "top", "sortOptions", "textSearch", "metadata", "tag", "navigationHints" };
        }

        internal override JObject ToServiceObject()
        {
            var jObj = base.ToServiceObject();

            if (PersistentObject != null)
                jObj["persistentObject"] = PersistentObject.ToServiceObject();

            if (Columns != null)
                jObj["columns"] = new JArray(Columns.Select(col => col.ToServiceObject()));

            // Emit only when set (mirrors the server's EmitDefaultValue=false): allSelected=true tells the
            // server to operate on the full result set, treating any posted selectedItems as exclusions.
            if (AllSelected)
                jObj["allSelected"] = true;

            return jObj;
        }

        #endregion

        public event NotifyCollectionChangedEventHandler CollectionChanged = delegate { };

        public QueryResultItem this[int index]
        {
            get
            {
                items.TryGetValue(index, out var result);

                return result;
            }
        }

        public int Count => maxKey + 1;

        public event EventHandler<OpenQueryItemEventArgs> OpenItem = delegate { };
        public event EventHandler<NotificationChangedEventArgs> NotificationChanged = delegate { };
    }
}