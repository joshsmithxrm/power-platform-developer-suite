using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;

namespace PPDS.Dataverse.Client
{
    /// <summary>
    /// Abstraction over ServiceClient providing core Dataverse operations.
    /// Extends <see cref="IOrganizationServiceAsync2"/> with additional Dataverse-specific properties.
    /// </summary>
    public interface IDataverseClient : IOrganizationServiceAsync2
    {
        /// <summary>
        /// Gets a value indicating whether the connection is ready for operations.
        /// </summary>
        bool IsReady { get; }

        /// <summary>
        /// Gets the server-recommended degree of parallelism for bulk operations.
        /// </summary>
        int RecommendedDegreesOfParallelism { get; }

        /// <summary>
        /// Gets the connected organization ID.
        /// </summary>
        Guid? ConnectedOrgId { get; }

        /// <summary>
        /// Gets the connected organization friendly name.
        /// </summary>
        string ConnectedOrgFriendlyName { get; }

        /// <summary>
        /// Gets the connected organization unique name.
        /// </summary>
        string ConnectedOrgUniqueName { get; }

        /// <summary>
        /// Gets the connected organization version.
        /// </summary>
        Version? ConnectedOrgVersion { get; }

        /// <summary>
        /// Gets the last error message from the service.
        /// Returns null when no error has occurred or the client is in a healthy state.
        /// </summary>
        string? LastError { get; }

        /// <summary>
        /// Gets the last exception from the service.
        /// Returns null when no exception has occurred or the client is in a healthy state.
        /// </summary>
        Exception? LastException { get; }

        /// <summary>
        /// Gets or sets the caller ID for impersonation.
        /// </summary>
        Guid CallerId { get; set; }

        /// <summary>
        /// Gets or sets the caller AAD object ID for impersonation.
        /// </summary>
        Guid? CallerAADObjectId { get; set; }

        /// <summary>
        /// Gets or sets the maximum number of retry attempts for transient failures.
        /// </summary>
        int MaxRetryCount { get; set; }

        /// <summary>
        /// Gets or sets the pause time between retry attempts.
        /// </summary>
        TimeSpan RetryPauseTime { get; set; }

        /// <summary>
        /// Creates a clone of this client that shares the underlying connection.
        /// Cloning is significantly faster than creating a new connection.
        /// </summary>
        /// <returns>A cloned client instance.</returns>
        IDataverseClient Clone();

        /// <summary>
        /// GETs a raw WebAPI query string and returns the response body as JSON.
        /// Used to traverse OData navigation properties not exposed as SDK attributes.
        /// Returns null on 404 or if the response is empty.
        /// </summary>
        Task<string?> GetRawWebApiAsync(string queryString, CancellationToken ct);

        /// <summary>
        /// Sends one Web API request and returns the response body (empty when there is none). For the operations the
        /// organization service does not carry out, such as changing the required level of a column.
        /// </summary>
        /// <param name="method">The HTTP method.</param>
        /// <param name="path">The path relative to the versioned Web API root, with its values already escaped.</param>
        /// <param name="body">The JSON body, or null for none.</param>
        /// <param name="headers">
        /// Extra request headers, or null for none. <c>Consistency: Strong</c> makes Dataverse answer from its current
        /// definitions, not from a cache that may be behind; where Dataverse does not support it, the request is not sent.
        /// </param>
        /// <param name="ct">Cancellation token.</param>
        /// <exception cref="System.ServiceModel.FaultException{OrganizationServiceFault}">
        /// Dataverse refused the request: the same exception the organization service methods throw, with the same error code.
        /// </exception>
        /// <exception cref="HttpRequestException">
        /// The request failed without a Dataverse error code: no connection, or an answer that is not from Dataverse, such
        /// as the error page of a gateway. The HTTP status is often not known then, because ServiceClient does not pass it on.
        /// </exception>
        /// <exception cref="TimeoutException">There was no answer in time. A write may have been carried out.</exception>
        /// <exception cref="NotSupportedException">Strong consistency was asked for and this Dataverse version has none.</exception>
        Task<string> SendWebApiAsync(HttpMethod method, string path, string? body,
            IReadOnlyDictionary<string, string>? headers, CancellationToken ct);
    }
}
