namespace PPDS.Migration.Constants
{
    /// <summary>The names of the user table and its columns that the user mapping reads.</summary>
    internal static class SystemUser
    {
        internal const string EntityLogicalName = EntityNames.SystemUser;

        internal static class Fields
        {
            internal const string SystemUserId = "systemuserid";
            internal const string FullName = "fullname";
            internal const string DomainName = "domainname";
            internal const string InternalEMailAddress = "internalemailaddress";
            internal const string AzureActiveDirectoryObjectId = "azureactivedirectoryobjectid";
            internal const string IsDisabled = "isdisabled";
            internal const string AccessMode = "accessmode";
            internal const string BusinessUnitId = "businessunitid";
        }
    }
}
