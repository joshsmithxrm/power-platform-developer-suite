using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.PowerPlatform.Dataverse.Client.Exceptions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Internal;

namespace PPDS.Dataverse.Client
{
    /// <summary>
    /// Implementation of <see cref="IDataverseClient"/> that wraps a <see cref="ServiceClient"/>.
    /// Provides a consistent abstraction over the Dataverse SDK.
    /// </summary>
    internal class DataverseClient : IDataverseClient, IDisposable
    {
        private const string ConsistencyHeader = "Consistency";

        private readonly ServiceClient _serviceClient;
        private bool _disposed;

        /// <summary>
        /// Initializes a new instance of the <see cref="DataverseClient"/> class.
        /// </summary>
        /// <param name="serviceClient">The underlying ServiceClient to wrap.</param>
        /// <exception cref="ArgumentNullException">Thrown when serviceClient is null.</exception>
        public DataverseClient(ServiceClient serviceClient)
        {
            _serviceClient = serviceClient ?? throw new ArgumentNullException(nameof(serviceClient));
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="DataverseClient"/> class using a connection string.
        /// </summary>
        /// <param name="connectionString">The Dataverse connection string.</param>
        /// <exception cref="ArgumentException">Thrown when connectionString is null or empty.</exception>
        public DataverseClient(string connectionString)
        {
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new ArgumentException("Connection string cannot be null or empty.", nameof(connectionString));
            }

            InteractiveSignInGuard.ThrowIfInteractiveConnectionString(connectionString);
            _serviceClient = new ServiceClient(connectionString);
        }

        /// <inheritdoc />
        public bool IsReady => _serviceClient.IsReady;

        /// <inheritdoc />
        public int RecommendedDegreesOfParallelism => _serviceClient.RecommendedDegreesOfParallelism;

        /// <inheritdoc />
        public Guid? ConnectedOrgId => _serviceClient.ConnectedOrgId;

        /// <inheritdoc />
        public string ConnectedOrgFriendlyName => _serviceClient.ConnectedOrgFriendlyName;

        /// <inheritdoc />
        public string ConnectedOrgUniqueName => _serviceClient.ConnectedOrgUniqueName;

        /// <inheritdoc />
        public Version? ConnectedOrgVersion => _serviceClient.ConnectedOrgVersion;

        /// <inheritdoc />
        public string? LastError => _serviceClient.LastError;

        /// <inheritdoc />
        public Exception? LastException => _serviceClient.LastException;

        /// <inheritdoc />
        public Guid CallerId
        {
            get => _serviceClient.CallerId;
            set => _serviceClient.CallerId = value;
        }

        /// <inheritdoc />
        public Guid? CallerAADObjectId
        {
            get => _serviceClient.CallerAADObjectId;
            set => _serviceClient.CallerAADObjectId = value;
        }

        /// <inheritdoc />
        public int MaxRetryCount
        {
            get => _serviceClient.MaxRetryCount;
            set => _serviceClient.MaxRetryCount = value;
        }

        /// <inheritdoc />
        public TimeSpan RetryPauseTime
        {
            get => _serviceClient.RetryPauseTime;
            set => _serviceClient.RetryPauseTime = value;
        }

        /// <inheritdoc />
        public IDataverseClient Clone()
        {
            return new DataverseClient(_serviceClient.Clone());
        }

        #region IOrganizationService Implementation

        /// <inheritdoc />
        public Guid Create(Entity entity)
        {
            return _serviceClient.Create(entity);
        }

        /// <inheritdoc />
        public Entity Retrieve(string entityName, Guid id, ColumnSet columnSet)
        {
            return _serviceClient.Retrieve(entityName, id, columnSet);
        }

        /// <inheritdoc />
        public void Update(Entity entity)
        {
            _serviceClient.Update(entity);
        }

        /// <inheritdoc />
        public void Delete(string entityName, Guid id)
        {
            _serviceClient.Delete(entityName, id);
        }

        /// <inheritdoc />
        public OrganizationResponse Execute(OrganizationRequest request)
        {
            return _serviceClient.Execute(request);
        }

        /// <inheritdoc />
        public void Associate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities)
        {
            _serviceClient.Associate(entityName, entityId, relationship, relatedEntities);
        }

        /// <inheritdoc />
        public void Disassociate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities)
        {
            _serviceClient.Disassociate(entityName, entityId, relationship, relatedEntities);
        }

        /// <inheritdoc />
        public EntityCollection RetrieveMultiple(QueryBase query)
        {
            return _serviceClient.RetrieveMultiple(query);
        }

        #endregion

        #region IOrganizationServiceAsync Implementation

        /// <inheritdoc />
        public Task<Guid> CreateAsync(Entity entity)
        {
            return _serviceClient.CreateAsync(entity);
        }

        /// <inheritdoc />
        public Task<Entity> RetrieveAsync(string entityName, Guid id, ColumnSet columnSet)
        {
            return _serviceClient.RetrieveAsync(entityName, id, columnSet);
        }

        /// <inheritdoc />
        public Task UpdateAsync(Entity entity)
        {
            return _serviceClient.UpdateAsync(entity);
        }

        /// <inheritdoc />
        public Task DeleteAsync(string entityName, Guid id)
        {
            return _serviceClient.DeleteAsync(entityName, id);
        }

        /// <inheritdoc />
        public Task<OrganizationResponse> ExecuteAsync(OrganizationRequest request)
        {
            return _serviceClient.ExecuteAsync(request);
        }

        /// <inheritdoc />
        public Task AssociateAsync(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities)
        {
            return _serviceClient.AssociateAsync(entityName, entityId, relationship, relatedEntities);
        }

        /// <inheritdoc />
        public Task DisassociateAsync(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities)
        {
            return _serviceClient.DisassociateAsync(entityName, entityId, relationship, relatedEntities);
        }

        /// <inheritdoc />
        public Task<EntityCollection> RetrieveMultipleAsync(QueryBase query)
        {
            return _serviceClient.RetrieveMultipleAsync(query);
        }

        #endregion

        #region IOrganizationServiceAsync2 Implementation

        /// <inheritdoc />
        public Task<Guid> CreateAsync(Entity entity, CancellationToken cancellationToken)
        {
            return _serviceClient.CreateAsync(entity, cancellationToken);
        }

        /// <inheritdoc />
        public Task<Entity> CreateAndReturnAsync(Entity entity, CancellationToken cancellationToken)
        {
            return _serviceClient.CreateAndReturnAsync(entity, cancellationToken);
        }

        /// <inheritdoc />
        public Task<Entity> RetrieveAsync(string entityName, Guid id, ColumnSet columnSet, CancellationToken cancellationToken)
        {
            return _serviceClient.RetrieveAsync(entityName, id, columnSet, cancellationToken);
        }

        /// <inheritdoc />
        public Task UpdateAsync(Entity entity, CancellationToken cancellationToken)
        {
            return _serviceClient.UpdateAsync(entity, cancellationToken);
        }

        /// <inheritdoc />
        public Task DeleteAsync(string entityName, Guid id, CancellationToken cancellationToken)
        {
            return _serviceClient.DeleteAsync(entityName, id, cancellationToken);
        }

        /// <inheritdoc />
        public Task<OrganizationResponse> ExecuteAsync(OrganizationRequest request, CancellationToken cancellationToken)
        {
            return _serviceClient.ExecuteAsync(request, cancellationToken);
        }

        /// <inheritdoc />
        public Task AssociateAsync(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities, CancellationToken cancellationToken)
        {
            return _serviceClient.AssociateAsync(entityName, entityId, relationship, relatedEntities, cancellationToken);
        }

        /// <inheritdoc />
        public Task DisassociateAsync(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities, CancellationToken cancellationToken)
        {
            return _serviceClient.DisassociateAsync(entityName, entityId, relationship, relatedEntities, cancellationToken);
        }

        /// <inheritdoc />
        public Task<EntityCollection> RetrieveMultipleAsync(QueryBase query, CancellationToken cancellationToken)
        {
            return _serviceClient.RetrieveMultipleAsync(query, cancellationToken);
        }

        #endregion

        /// <inheritdoc />
        public async Task<string?> GetRawWebApiAsync(string queryString, CancellationToken ct)
        {
            using var response = await _serviceClient.ExecuteWebRequestAsync(HttpMethod.Get, queryString, string.Empty, null, "application/json", ct);
            if (!response.IsSuccessStatusCode)
                return null;
            return await response.Content.ReadAsStringAsync(ct);
        }

        /// <inheritdoc />
        public async Task<string> SendWebApiAsync(HttpMethod method, string path, string? body,
            IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        {
            var customHeaders = headers?.ToDictionary(h => h.Key, h => new List<string> { h.Value }, StringComparer.OrdinalIgnoreCase);
            // ServiceClient removes this header from a request and sends it only while its own property is on. The property
            // is on for this request only: the client is used for others afterwards.
            var strong = customHeaders != null && customHeaders.Remove(ConsistencyHeader, out var consistency)
                && consistency is ["Strong"];
            var before = _serviceClient.ForceServerMetadataCacheConsistency;
            try
            {
                if (strong && !before)
                {
                    _serviceClient.ForceServerMetadataCacheConsistency = true;
                    if (!_serviceClient.ForceServerMetadataCacheConsistency)
                        throw new NotSupportedException("This version of Dataverse does not take a read with strong consistency.");
                }

                using var response = await _serviceClient.ExecuteWebRequestAsync(
                    method, path, body ?? string.Empty, customHeaders, "application/json", ct).ConfigureAwait(false);
                var content = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                return response.IsSuccessStatusCode
                    ? content
                    : throw WebApiFailure.ToException(response.StatusCode, content, response.Headers.RetryAfter?.ToString(), null);
            }
            catch (HttpOperationException ex)
            {
                // ServiceClient throws this for a refusal, with the Dataverse error only in the response body.
                string? retryAfter = null;
                if (ex.Response?.Headers != null && ex.Response.Headers.TryGetValue("Retry-After", out var values))
                    retryAfter = values?.FirstOrDefault();
                throw WebApiFailure.ToException(ex.Response?.StatusCode, ex.Response?.Content, retryAfter, ex);
            }
            catch (Exception ex) when (ex is NullReferenceException || ex.Source == "Newtonsoft.Json")
            {
                // ServiceClient reads every refusal as Dataverse's JSON error while it logs it. On anything else, such as
                // the error page of a gateway, that fails and its own parsing error replaces the refusal and its status.
                throw new HttpRequestException(
                    "The Dataverse Web API request failed with an answer that is not from Dataverse, such as the error page of a gateway.", ex);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                // HttpClient reports its own timeout as a cancellation, although the caller cancelled nothing.
                throw new TimeoutException("The Dataverse Web API did not answer in time.", ex);
            }
            finally
            {
                if (strong && !before)
                    _serviceClient.ForceServerMetadataCacheConsistency = false;
            }
        }

        /// <summary>
        /// Disposes of the client and releases resources.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Disposes of managed resources.
        /// </summary>
        /// <param name="disposing">Whether to dispose managed resources.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (_disposed)
            {
                return;
            }

            if (disposing)
            {
                _serviceClient.Dispose();
            }

            _disposed = true;
        }
    }
}
