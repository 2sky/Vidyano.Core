using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Vidyano.ViewModel;

namespace Vidyano
{
    /// <summary>
    /// Several service calls sent as one <c>ExecuteBatch</c> request: one round trip, authentication and session
    /// handling once, and the steps run server-side in the order they were added. Create one with
    /// <see cref="Client.CreateBatch"/>, add steps, then <see cref="ExecuteAsync"/>; each step's result is read from
    /// the <see cref="BatchStep{T}"/> its method returned.
    /// <para>Pass a step where a later step takes a parent or query to chain them: the server feeds the earlier
    /// step's result in, so e.g. loading a PersistentObject and running an action on it is still one request.</para>
    /// <para>A failed step doesn't stop the batch: its error lands in <see cref="BatchStep{T}.Notification"/> (a step
    /// that depends on it then fails too). Steps are raw service calls — no client-side action hooks
    /// (<see cref="Hooks.OnAction"/>, <c>ClientActions</c>), retry dialogs or streaming actions; use
    /// <see cref="Client.ExecuteActionAsync"/> for those.</para>
    /// </summary>
    public sealed class RequestBatch
    {
        private readonly Client client;
        private readonly List<BatchStep> steps = new List<BatchStep>();
        private bool executed;

        internal RequestBatch(Client client)
        {
            this.client = client;
        }

        /// <summary>Adds a <c>GetQuery</c> step (see <see cref="Client.GetQueryAsync"/>).</summary>
        public BatchStep<Query> GetQuery(string id, BatchInput<PersistentObject> parent = default)
        {
            if (string.IsNullOrEmpty(id))
                throw new ArgumentException("A query id is required.", nameof(id));

            var step = new BatchStep<Query>(this, steps.Count, "GetQuery", "query",
                json => client.Hooks.OnConstruct(client, json, parent.Step != null ? parent.Step.Result : parent.Value, false));
            step.Request["id"] = id;
            step.Set("parent", parent);

            return Add(step);
        }

        /// <summary>Adds a <c>GetPersistentObject</c> step (see <see cref="Client.GetPersistentObjectAsync"/>).</summary>
        public BatchStep<PersistentObject> GetPersistentObject(string id, string objectId = null, BatchInput<PersistentObject> parent = default, bool isNew = false)
        {
            if (string.IsNullOrEmpty(id))
                throw new ArgumentException("A PersistentObject type id is required.", nameof(id));

            var step = new BatchStep<PersistentObject>(this, steps.Count, "GetPersistentObject", "persistentObject", ConstructPersistentObject);
            step.Request["persistentObjectTypeId"] = id;
            step.Request["objectId"] = objectId;
            step.Set("parent", parent);
            if (isNew)
                step.Request["isNew"] = true;

            return Add(step);
        }

        /// <summary>Adds an <c>ExecuteQuery</c> step (see <see cref="Client.ExecuteQueryAsync"/>); its result is the raw
        /// query result, as <see cref="Client.ExecuteQueryAsync"/> returns it.</summary>
        public BatchStep<JObject> ExecuteQuery(BatchInput<Query> query, BatchInput<PersistentObject> parent = default, bool asLookup = false, ColumnOverride[] columnOverrides = null)
        {
            if (query.IsEmpty)
                throw new ArgumentNullException(nameof(query));

            var step = new BatchStep<JObject>(this, steps.Count, "ExecuteQuery", "queryResult", json => json);
            step.Set("query", query);
            step.Set("parent", parent);
            step.Request["asLookup"] = asLookup;
            if (columnOverrides != null && columnOverrides.Length > 0)
                step.Request["columnOverrides"] = JArray.FromObject(columnOverrides);

            return Add(step);
        }

        /// <summary>Adds an <c>ExecuteAction</c> step (see <see cref="Client.ExecuteActionAsync"/>, without its client-side
        /// hooks); its result is the PersistentObject the action returned, if any.</summary>
        public BatchStep<PersistentObject> ExecuteAction(string action, BatchInput<PersistentObject> parent = default, BatchInput<Query> query = default, QueryResultItem[] selectedItems = null, Dictionary<string, string> parameters = null)
        {
            if (string.IsNullOrEmpty(action))
                throw new ArgumentException("An action name is required.", nameof(action));
            if ((action.StartsWith("PersistentObject.") || query.IsEmpty) && parent.IsEmpty)
                throw new ArgumentNullException(nameof(parent));

            var step = new BatchStep<PersistentObject>(this, steps.Count, "ExecuteAction", "persistentObject", ConstructPersistentObject);
            step.Request["action"] = action;
            step.Set("parent", parent);
            step.Set("query", query);
            // A query action always carries a selection array, as in Client.ExecuteActionAsync.
            step.Request["selectedItems"] = selectedItems != null ? new JArray(selectedItems.Select(i => i?.ToServiceObject()))
                : !query.IsEmpty ? new JArray() : null;
            step.Request["parameters"] = parameters != null ? JObject.FromObject(parameters) : null;

            return Add(step);
        }

        /// <summary>Sends every step in one request and fills in their results. A batch runs once; an empty batch
        /// sends nothing. Throws, like the single calls, when the request as a whole fails (e.g. not signed in).</summary>
        public async Task ExecuteAsync()
        {
            if (executed)
                throw new InvalidOperationException("This batch was already executed.");
            executed = true;

            if (steps.Count == 0)
                return;

            var responses = await client.PostBatchAsync(new JArray(steps.Select(s => s.ToServiceObject()))).ConfigureAwait(false);
            for (var i = 0; i < steps.Count; i++)
                steps[i].Complete(responses.ElementAtOrDefault(i) as JObject);
        }

        internal bool Owns(BatchStep step) => step.Batch == this;

        private BatchStep<T> Add<T>(BatchStep<T> step) where T : class
        {
            if (executed)
                throw new InvalidOperationException("This batch was already executed.");

            steps.Add(step);
            return step;
        }

        private PersistentObject ConstructPersistentObject(JObject json) => client.Hooks.OnConstruct(client, json);
    }

    /// <summary>A step of a <see cref="RequestBatch"/>. Its outcome is known once the batch has executed.</summary>
    public abstract class BatchStep
    {
        private readonly string type;
        private readonly List<JObject> assignments = new List<JObject>();
        private bool completed;

        private protected BatchStep(RequestBatch batch, int index, string type, string resultPath)
        {
            Batch = batch;
            Index = index;
            this.type = type;
            ResultPath = resultPath;
        }

        internal RequestBatch Batch { get; }

        internal int Index { get; }

        internal string ResultPath { get; }

        internal JObject Request { get; } = new JObject();

        /// <summary>The step's error (or other) notification, or <c>null</c> when it has none.</summary>
        public string Notification
        {
            get
            {
                EnsureCompleted();
                return NotificationCore;
            }
        }

        /// <summary>The type of <see cref="Notification"/>.</summary>
        public NotificationType NotificationType
        {
            get
            {
                EnsureCompleted();
                return NotificationTypeCore;
            }
        }

        private protected string NotificationCore { get; set; }

        private protected NotificationType NotificationTypeCore { get; set; }

        internal void Set<T>(string target, BatchInput<T> input) where T : ViewModelBase
        {
            if (input.Step != null)
            {
                if (!Batch.Owns(input.Step))
                    throw new ArgumentException("A step can only be chained to a step of the same batch.", target);

                // The server copies the earlier step's result into this step's request. Both paths name its C# properties
                // (case-sensitive, PascalCase), not the camelCase JSON keys.
                assignments.Add(new JObject
                {
                    ["source"] = $"Responses[{input.Step.Index}].{ToPascalCase(input.Step.ResultPath)}",
                    ["target"] = ToPascalCase(target),
                });
            }
            else if (input.Value != null)
                Request[target] = input.Value.ToServiceObject();
        }

        private static string ToPascalCase(string name) => char.ToUpperInvariant(name[0]) + name.Substring(1);

        internal JObject ToServiceObject()
        {
            var step = new JObject { ["type"] = type, ["request"] = Request };
            if (assignments.Count > 0)
                step["assignments"] = new JArray(assignments);

            return step;
        }

        internal void Complete(JObject response)
        {
            completed = true;

            var notification = (string)response?["notification"];
            if (!string.IsNullOrEmpty(notification))
            {
                NotificationCore = notification;
                NotificationTypeCore = Query.ParseNotificationType(response["notificationType"]);
            }

            OnComplete(response?[ResultPath] as JObject);
        }

        private protected abstract void OnComplete(JObject result);

        private protected void EnsureCompleted()
        {
            if (!completed)
                throw new InvalidOperationException("The batch has not been executed yet.");
        }
    }

    /// <summary>A step of a <see cref="RequestBatch"/> that produces a <typeparamref name="T"/>. Pass it to a later
    /// step's parent or query to feed this step's result in server-side.</summary>
    public sealed class BatchStep<T> : BatchStep where T : class
    {
        private readonly Func<JObject, T> construct;
        private T result;

        internal BatchStep(RequestBatch batch, int index, string type, string resultPath, Func<JObject, T> construct)
            : base(batch, index, type, resultPath)
        {
            this.construct = construct;
        }

        /// <summary>The step's result, or <c>null</c> when it failed (see <see cref="BatchStep.Notification"/>) or
        /// returned nothing.</summary>
        public T Result
        {
            get
            {
                EnsureCompleted();
                return result;
            }
        }

        private protected override void OnComplete(JObject json)
        {
            if (json == null)
                return;

            result = construct(json);

            // As in Client.GetPersistentObjectAsync: an error PersistentObject is the step's failure, not its result.
            if (result is PersistentObject po && po.FullTypeName == "Vidyano.Error")
            {
                result = null;
                NotificationCore = po.Notification;
                NotificationTypeCore = NotificationType.Error;
            }
        }
    }

    /// <summary>A parent or query argument of a <see cref="RequestBatch"/> step: either a value the client already has,
    /// or an earlier <see cref="BatchStep{T}"/> of the same batch whose result the server feeds in.</summary>
    public readonly struct BatchInput<T> where T : ViewModelBase
    {
        private BatchInput(T value, BatchStep<T> step)
        {
            Value = value;
            Step = step;
        }

        internal T Value { get; }

        internal BatchStep<T> Step { get; }

        internal bool IsEmpty => Value == null && Step == null;

        /// <summary>Uses a value the client already has.</summary>
        public static implicit operator BatchInput<T>(T value) => new BatchInput<T>(value, null);

        /// <summary>Uses the result of an earlier step of the same batch.</summary>
        public static implicit operator BatchInput<T>(BatchStep<T> step) => new BatchInput<T>(null, step);
    }
}
