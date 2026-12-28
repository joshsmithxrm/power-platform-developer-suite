using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Resilience;
using PPDS.Internal;

namespace PPDS.Dataverse.Pooling
{
    /// <summary>
    /// A client wrapper that returns the connection to the pool on dispose.
    /// Automatically detects and records throttle events via <see cref="ThrottleDetector"/>.
    /// </summary>
    internal sealed class PooledClient : IPooledClient
    {
        private readonly IDataverseClient _client;
        private readonly Action<PooledClient> _returnToPool;
        private readonly ThrottleDetector _throttleDetector;
        private readonly Guid _originalCallerId;
        private readonly Guid? _originalCallerAADObjectId;
        private readonly int _originalMaxRetryCount;
        private readonly TimeSpan _originalRetryPauseTime;
        private int _returned;

        /// <summary>
        /// Initializes a new instance of the <see cref="PooledClient"/> class.
        /// </summary>
        /// <param name="client">The underlying client.</param>
        /// <param name="connectionName">The name of the connection configuration.</param>
        /// <param name="returnToPool">Action to call when returning to pool.</param>
        /// <param name="onThrottle">Optional callback when throttle is detected (connectionName, retryAfter).</param>
        internal PooledClient(
            IDataverseClient client,
            string connectionName,
            Action<PooledClient> returnToPool,
            Action<string, TimeSpan>? onThrottle = null)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _returnToPool = returnToPool ?? throw new ArgumentNullException(nameof(returnToPool));
            ConnectionName = connectionName ?? throw new ArgumentNullException(nameof(connectionName));
            ConnectionId = Guid.NewGuid();
            CreatedAt = DateTime.UtcNow;
            LastUsedAt = DateTime.UtcNow;

            _throttleDetector = new ThrottleDetector(connectionName, onThrottle);

            // Store original values for reset
            _originalCallerId = _client.CallerId;
            _originalCallerAADObjectId = _client.CallerAADObjectId;
            _originalMaxRetryCount = _client.MaxRetryCount;
            _originalRetryPauseTime = _client.RetryPauseTime;
        }

        /// <inheritdoc />
        public Guid ConnectionId { get; }

        /// <inheritdoc />
        public string ConnectionName { get; }

        /// <inheritdoc />
        public string DisplayName
        {
            get
            {
                try
                {
                    var orgName = ConnectedOrgFriendlyName;

                    // If org name is empty or already included in ConnectionName, use as-is.
                    // ProfileConnectionSource includes environment name in the connection name,
                    // so we avoid double-appending.
                    if (string.IsNullOrEmpty(orgName) || ConnectionName.Contains(orgName, StringComparison.OrdinalIgnoreCase))
                    {
                        return ConnectionName;
                    }

                    return $"{ConnectionName}@{orgName}";
                }
                catch
                {
                    // ConnectedOrgFriendlyName can throw if the connection isn't fully
                    // initialized or has auth issues. Fall back to just the connection name.
                    return ConnectionName;
                }
            }
        }

        /// <inheritdoc />
        public DateTime CreatedAt { get; }

        /// <inheritdoc />
        public DateTime LastUsedAt { get; internal set; }

        /// <inheritdoc />
        public bool IsInvalid { get; private set; }

        /// <inheritdoc />
        public string? InvalidReason { get; private set; }

        /// <inheritdoc />
        public void MarkInvalid(string reason)
        {
            IsInvalid = true;
            InvalidReason = reason;
        }

        /// <inheritdoc />
        public bool IsReady => _client.IsReady;

        /// <inheritdoc />
        public int RecommendedDegreesOfParallelism => _client.RecommendedDegreesOfParallelism;

        /// <inheritdoc />
        public Guid? ConnectedOrgId => _client.ConnectedOrgId;

        /// <inheritdoc />
        public string ConnectedOrgFriendlyName => _client.ConnectedOrgFriendlyName;

        /// <inheritdoc />
        public string ConnectedOrgUniqueName => _client.ConnectedOrgUniqueName;

        /// <inheritdoc />
        public Version? ConnectedOrgVersion => _client.ConnectedOrgVersion;

        /// <inheritdoc />
        public string? LastError => _client.LastError;

        /// <inheritdoc />
        public Exception? LastException => _client.LastException;

        /// <inheritdoc />
        public Guid CallerId
        {
            get => _client.CallerId;
            set => _client.CallerId = value;
        }

        /// <inheritdoc />
        public Guid? CallerAADObjectId
        {
            get => _client.CallerAADObjectId;
            set => _client.CallerAADObjectId = value;
        }

        /// <inheritdoc />
        public int MaxRetryCount
        {
            get => _client.MaxRetryCount;
            set => _client.MaxRetryCount = value;
        }

        /// <inheritdoc />
        public TimeSpan RetryPauseTime
        {
            get => _client.RetryPauseTime;
            set => _client.RetryPauseTime = value;
        }

        /// <inheritdoc />
        public IDataverseClient Clone() => _client.Clone();

        /// <inheritdoc />
        public Task<string?> GetRawWebApiAsync(string queryString, CancellationToken ct)
            => _client.GetRawWebApiAsync(queryString, ct);

        /// <inheritdoc />
        public Task<string> SendWebApiAsync(HttpMethod method, string path, string? body,
            IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
            => method == HttpMethod.Get || method == HttpMethod.Head || method == HttpMethod.Options
                ? _throttleDetector.ExecuteAsync(() => _client.SendWebApiAsync(method, path, body, headers, ct))
                : WriteAsync(() => _client.SendWebApiAsync(method, path, body, headers, ct), ct);

        /// <summary>
        /// Updates the last used timestamp.
        /// </summary>
        internal void UpdateLastUsed()
        {
            LastUsedAt = DateTime.UtcNow;
        }

        /// <summary>
        /// Resets the client to its original state and marks it available for reuse.
        /// </summary>
        internal void Reset()
        {
            _client.CallerId = _originalCallerId;
            _client.CallerAADObjectId = _originalCallerAADObjectId;
            _client.MaxRetryCount = _originalMaxRetryCount;
            _client.RetryPauseTime = _originalRetryPauseTime;

            // Reset the invalid state
            IsInvalid = false;
            InvalidReason = null;

            // Reset the returned flag so this client can be returned again on next use
            Interlocked.Exchange(ref _returned, 0);
        }

        /// <summary>
        /// Applies options to the client.
        /// </summary>
        internal void ApplyOptions(DataverseClientOptions options)
        {
            if (options.CallerId.HasValue)
            {
                _client.CallerId = options.CallerId.Value;
            }

            if (options.CallerAADObjectId.HasValue)
            {
                _client.CallerAADObjectId = options.CallerAADObjectId;
            }

            if (options.MaxRetryCount.HasValue)
            {
                _client.MaxRetryCount = options.MaxRetryCount.Value;
            }

            if (options.RetryPauseTime.HasValue)
            {
                _client.RetryPauseTime = options.RetryPauseTime.Value;
            }
        }

        /// <summary>
        /// Forces disposal of the underlying client without returning to pool.
        /// </summary>
        internal void ForceDispose()
        {
            if (_client is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }

        #region Writes without an answer

        // The names of the SDK's messages that only read start with one of these. Any other message counts as a write.
        private static readonly string[] ReadPrefixes =
            ["Retrieve", "Get", "Is", "CanBe", "CanManyToMany", "WhoAmI", "Export", "Download", "Validate", "Query", "FetchXml", "Initialize"];

        internal static bool IsRead(OrganizationRequest request) => request?.RequestName is { } name
            && Array.Exists(ReadPrefixes, prefix => name.StartsWith(prefix, StringComparison.Ordinal))
            // GetQuoteProductsFromOpportunity and its two siblings copy the products into the quote, order or invoice.
            && !name.EndsWith("ProductsFromOpportunity", StringComparison.Ordinal);

        private void Write(Action send) => Write(() => { send(); return true; });

        private T Write<T>(Func<T> send)
        {
            try
            {
                return _throttleDetector.Execute(send);
            }
            catch (Exception ex) when (MarkIfUnanswered(ex))
            {
                throw;
            }
        }

        private Task WriteAsync(Func<Task> send, CancellationToken cancellationToken = default) =>
            WriteAsync(async () => { await send().ConfigureAwait(false); return true; }, cancellationToken);

        private async Task<T> WriteAsync<T>(Func<Task<T>> send, CancellationToken cancellationToken = default)
        {
            var cancelledBefore = cancellationToken.IsCancellationRequested;
            try
            {
                return await _throttleDetector.ExecuteAsync(send).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancelledBefore && MarkIfUnanswered(ex))
            {
                throw;
            }
        }

        /// <summary>Notes on the exception that the request may have been carried out. The exception itself stays as it is.</summary>
        private static bool MarkIfUnanswered(Exception ex)
        {
            if (WriteTransport.IsUnanswered(ex))
                ex.Data[ErrorCodeData.WriteNotAnswered] = true;
            return false;
        }

        #endregion

        #region IOrganizationService Implementation

        /// <inheritdoc />
        public Guid Create(Entity entity) =>
            Write(() => _client.Create(entity));

        /// <inheritdoc />
        public Entity Retrieve(string entityName, Guid id, ColumnSet columnSet) =>
            _throttleDetector.Execute(() => _client.Retrieve(entityName, id, columnSet));

        /// <inheritdoc />
        public void Update(Entity entity) =>
            Write(() => _client.Update(entity));

        /// <inheritdoc />
        public void Delete(string entityName, Guid id) =>
            Write(() => _client.Delete(entityName, id));

        /// <inheritdoc />
        public OrganizationResponse Execute(OrganizationRequest request) =>
            IsRead(request) ? _throttleDetector.Execute(() => _client.Execute(request)) : Write(() => _client.Execute(request));

        /// <inheritdoc />
        public void Associate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) =>
            Write(() => _client.Associate(entityName, entityId, relationship, relatedEntities));

        /// <inheritdoc />
        public void Disassociate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) =>
            Write(() => _client.Disassociate(entityName, entityId, relationship, relatedEntities));

        /// <inheritdoc />
        public EntityCollection RetrieveMultiple(QueryBase query) =>
            _throttleDetector.Execute(() => _client.RetrieveMultiple(query));

        #endregion

        #region IOrganizationServiceAsync Implementation

        /// <inheritdoc />
        public Task<Guid> CreateAsync(Entity entity) =>
            WriteAsync(() => _client.CreateAsync(entity));

        /// <inheritdoc />
        public Task<Entity> RetrieveAsync(string entityName, Guid id, ColumnSet columnSet) =>
            _throttleDetector.ExecuteAsync(() => _client.RetrieveAsync(entityName, id, columnSet));

        /// <inheritdoc />
        public Task UpdateAsync(Entity entity) =>
            WriteAsync(() => _client.UpdateAsync(entity));

        /// <inheritdoc />
        public Task DeleteAsync(string entityName, Guid id) =>
            WriteAsync(() => _client.DeleteAsync(entityName, id));

        /// <inheritdoc />
        public Task<OrganizationResponse> ExecuteAsync(OrganizationRequest request) =>
            IsRead(request) ? _throttleDetector.ExecuteAsync(() => _client.ExecuteAsync(request)) : WriteAsync(() => _client.ExecuteAsync(request));

        /// <inheritdoc />
        public Task AssociateAsync(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) =>
            WriteAsync(() => _client.AssociateAsync(entityName, entityId, relationship, relatedEntities));

        /// <inheritdoc />
        public Task DisassociateAsync(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) =>
            WriteAsync(() => _client.DisassociateAsync(entityName, entityId, relationship, relatedEntities));

        /// <inheritdoc />
        public Task<EntityCollection> RetrieveMultipleAsync(QueryBase query) =>
            _throttleDetector.ExecuteAsync(() => _client.RetrieveMultipleAsync(query));

        #endregion

        #region IOrganizationServiceAsync2 Implementation

        /// <inheritdoc />
        public Task<Guid> CreateAsync(Entity entity, CancellationToken cancellationToken) =>
            WriteAsync(() => _client.CreateAsync(entity, cancellationToken), cancellationToken);

        /// <inheritdoc />
        public Task<Entity> CreateAndReturnAsync(Entity entity, CancellationToken cancellationToken) =>
            WriteAsync(() => _client.CreateAndReturnAsync(entity, cancellationToken), cancellationToken);

        /// <inheritdoc />
        public Task<Entity> RetrieveAsync(string entityName, Guid id, ColumnSet columnSet, CancellationToken cancellationToken) =>
            _throttleDetector.ExecuteAsync(() => _client.RetrieveAsync(entityName, id, columnSet, cancellationToken));

        /// <inheritdoc />
        public Task UpdateAsync(Entity entity, CancellationToken cancellationToken) =>
            WriteAsync(() => _client.UpdateAsync(entity, cancellationToken), cancellationToken);

        /// <inheritdoc />
        public Task DeleteAsync(string entityName, Guid id, CancellationToken cancellationToken) =>
            WriteAsync(() => _client.DeleteAsync(entityName, id, cancellationToken), cancellationToken);

        /// <inheritdoc />
        public Task<OrganizationResponse> ExecuteAsync(OrganizationRequest request, CancellationToken cancellationToken) =>
            IsRead(request)
                ? _throttleDetector.ExecuteAsync(() => _client.ExecuteAsync(request, cancellationToken))
                : WriteAsync(() => _client.ExecuteAsync(request, cancellationToken), cancellationToken);

        /// <inheritdoc />
        public Task AssociateAsync(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities, CancellationToken cancellationToken) =>
            WriteAsync(() => _client.AssociateAsync(entityName, entityId, relationship, relatedEntities, cancellationToken), cancellationToken);

        /// <inheritdoc />
        public Task DisassociateAsync(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities, CancellationToken cancellationToken) =>
            WriteAsync(() => _client.DisassociateAsync(entityName, entityId, relationship, relatedEntities, cancellationToken), cancellationToken);

        /// <inheritdoc />
        public Task<EntityCollection> RetrieveMultipleAsync(QueryBase query, CancellationToken cancellationToken) =>
            _throttleDetector.ExecuteAsync(() => _client.RetrieveMultipleAsync(query, cancellationToken));

        #endregion

        /// <inheritdoc />
        public void Dispose()
        {
            // Use Interlocked.Exchange to ensure we only return to pool once per checkout.
            // This prevents double-release of the semaphore if Dispose is called multiple times.
            // The flag is reset in Reset() when the connection is returned to the pool.
            if (Interlocked.Exchange(ref _returned, 1) != 0)
            {
                return;
            }

            _returnToPool(this);
        }

        /// <inheritdoc />
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
