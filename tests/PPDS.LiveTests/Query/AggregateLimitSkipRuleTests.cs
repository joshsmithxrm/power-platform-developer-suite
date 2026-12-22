using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using Xunit;

namespace PPDS.LiveTests.Query;

/// <summary>
/// The rule <see cref="QueryExecutorAllPagesLiveTests"/> uses to skip, rather than fail, on a table whose
/// aggregate reference count Dataverse refuses. Runs offline.
/// </summary>
public class AggregateLimitSkipRuleTests
{
    private const string ObservedMessage =
        "The maximum record limit of 50000 is exceeded. Reduce the number of aggregated or grouped records.";

    private static FaultException<OrganizationServiceFault> Fault(int errorCode, string message) =>
        new(new OrganizationServiceFault { ErrorCode = errorCode, Message = message }, new FaultReason(message));

    [Fact]
    public void RecognisesTheFaultCode_WhateverTheMessage()
    {
        Assert.True(QueryExecutorAllPagesLiveTests.IsAggregateLimitExceeded(
            Fault(unchecked((int)0x8004E023), "a message in another language")));
    }

    [Fact]
    public void RecognisesTheFaultCode_InAnInnerException()
    {
        var outer = new InvalidOperationException("wrapped", Fault(unchecked((int)0x8004E023), ObservedMessage));

        Assert.True(QueryExecutorAllPagesLiveTests.IsAggregateLimitExceeded(outer));
    }

    [Fact]
    public void RecognisesTheObservedMessage_WithoutTheCode()
    {
        Assert.True(QueryExecutorAllPagesLiveTests.IsAggregateLimitExceeded(new InvalidOperationException(ObservedMessage)));
    }

    [Fact]
    public void DoesNotSkipOnAnotherFault()
    {
        Assert.False(QueryExecutorAllPagesLiveTests.IsAggregateLimitExceeded(
            Fault(unchecked((int)0x80040217), "Could not find the entity.")));
    }
}
