namespace PPDS.Query.Tests.Transpilation;

/// <summary>
/// The FetchXML the previous release's generator (<c>FetchXmlGenerator</c> at develop e7b6896d, before the NOT rewrite)
/// generated for each statement: <c>### statement</c>, then its FetchXML, or <c>THROWS message</c>. Generated once with
/// that generator; used to check that a WHERE clause run without a client filter is generated as before whenever it
/// holds a condition that cannot be sent exactly.
/// </summary>
internal static class PreviousGeneratorOutput
{
    public const string Text = """""
### SELECT k FROM whererows WHERE NOT (num = 5)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="num" operator="eq" value="5" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT num = 5
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="num" operator="eq" value="5" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num > 5)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="num" operator="gt" value="5" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num <> 5)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="num" operator="ne" value="5" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (name IS NULL)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="name" operator="null" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (name IS NOT NULL)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="name" operator="not-null" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num = 5 AND name = 'dup')
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter type="and">
      <condition attribute="num" operator="eq" value="5" />
      <condition attribute="name" operator="eq" value="dup" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num = 5 OR num = 10)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter type="or">
      <condition attribute="num" operator="eq" value="5" />
      <condition attribute="num" operator="eq" value="10" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num IN (5, 10))
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="num" operator="in">
        <value>5</value>
        <value>10</value>
      </condition>
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE num = 5 AND NOT (name = 'dup')
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter type="and">
      <condition attribute="num" operator="eq" value="5" />
      <filter>
        <condition attribute="name" operator="eq" value="dup" />
      </filter>
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num > 0 AND num2 > 0)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter type="and">
      <condition attribute="num" operator="gt" value="0" />
      <condition attribute="num2" operator="gt" value="0" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE num = num2 OR name = 'Beta'
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <attribute name="num" />
    <attribute name="num2" />
    <filter type="or">
      <condition attribute="name" operator="eq" value="Beta" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num = num2)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <attribute name="num" />
    <attribute name="num2" />
  </entity>
</fetch>
### SELECT k FROM whererows WHERE num2 IS NULL OR num = num2
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <attribute name="num" />
    <attribute name="num2" />
    <filter type="or">
      <condition attribute="num2" operator="null" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (NOT (num = 5))
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="num" operator="eq" value="5" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num BETWEEN 0 AND 7)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="num" operator="between">
        <value>0</value>
        <value>7</value>
      </condition>
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num NOT BETWEEN 0 AND 7)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="num" operator="not-between">
        <value>0</value>
        <value>7</value>
      </condition>
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num NOT IN (5, 10))
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="num" operator="not-in">
        <value>5</value>
        <value>10</value>
      </condition>
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num IN (5, NULL))
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="num" operator="in">
        <value>5</value>
        <value></value>
      </condition>
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num NOT IN (5, NULL))
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="num" operator="not-in">
        <value>5</value>
        <value></value>
      </condition>
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num = NULL)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="num" operator="eq" value="" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num >= 5)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="num" operator="ge" value="5" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num <= 5)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="num" operator="le" value="5" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num < 5)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="num" operator="lt" value="5" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (5 = num)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="num" operator="eq" value="5" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num = 5 OR (num2 = 7 AND NOT name IS NULL))
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter type="or">
      <condition attribute="num" operator="eq" value="5" />
      <filter type="and">
        <condition attribute="num2" operator="eq" value="7" />
        <filter>
          <condition attribute="name" operator="not-null" />
        </filter>
      </filter>
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num = num2 AND name = 'dup')
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <attribute name="num" />
    <attribute name="num2" />
    <filter type="and">
      <condition attribute="name" operator="eq" value="dup" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num = num2 OR num2 IS NULL)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <attribute name="num" />
    <attribute name="num2" />
    <filter type="or">
      <condition attribute="num2" operator="null" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num > 0 OR num = num2)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <attribute name="num" />
    <attribute name="num2" />
    <filter type="or">
      <condition attribute="num" operator="gt" value="0" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE num = 5 AND (num = num2 OR name = 'Beta')
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <attribute name="num" />
    <attribute name="num2" />
    <filter type="and">
      <condition attribute="num" operator="eq" value="5" />
      <filter type="or">
        <condition attribute="name" operator="eq" value="Beta" />
      </filter>
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE (num = num2 OR name = 'Beta') OR k = 3
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <attribute name="num" />
    <attribute name="num2" />
    <filter type="or">
      <filter type="or">
        <condition attribute="name" operator="eq" value="Beta" />
      </filter>
      <condition attribute="k" operator="eq" value="3" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE k > 90 OR (k < 30 AND num = num2)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <attribute name="num" />
    <attribute name="num2" />
    <filter type="or">
      <condition attribute="k" operator="gt" value="90" />
      <filter type="and">
        <condition attribute="k" operator="lt" value="30" />
      </filter>
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num + 1 = 6)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <attribute name="num" />
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (name LIKE 'b%')
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="name" operator="begins-with" value="b" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (name NOT LIKE 'b%')
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="name" operator="not-begin-with" value="b" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (name LIKE '%u%')
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="name" operator="like" value="%u%" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num !< 5)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="num" operator="eq" value="5" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num !> 5)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="num" operator="eq" value="5" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num = 5 AND num2 = num)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <attribute name="num2" />
    <attribute name="num" />
    <filter type="and">
      <condition attribute="num" operator="eq" value="5" />
    </filter>
  </entity>
</fetch>
### SELECT k FROM whererows WHERE NOT (num2 BETWEEN num AND 7)
<fetch>
  <entity name="whererows">
    <attribute name="k" />
    <filter>
      <condition attribute="num2" operator="between">
        <value></value>
        <value>7</value>
      </condition>
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num = 5)
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter>
      <condition attribute="ppds_num" operator="eq" value="5" />
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT ppds_num = 5
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter>
      <condition attribute="ppds_num" operator="eq" value="5" />
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num > 5)
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter>
      <condition attribute="ppds_num" operator="gt" value="5" />
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num <> 5)
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter>
      <condition attribute="ppds_num" operator="ne" value="5" />
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_name IS NULL)
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter>
      <condition attribute="ppds_name" operator="null" />
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_name IS NOT NULL)
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter>
      <condition attribute="ppds_name" operator="not-null" />
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num = 5 AND ppds_name = 'dup')
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter type="and">
      <condition attribute="ppds_num" operator="eq" value="5" />
      <condition attribute="ppds_name" operator="eq" value="dup" />
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num = 5 OR ppds_num = 10)
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter type="or">
      <condition attribute="ppds_num" operator="eq" value="5" />
      <condition attribute="ppds_num" operator="eq" value="10" />
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num IN (5, 10))
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter>
      <condition attribute="ppds_num" operator="in">
        <value>5</value>
        <value>10</value>
      </condition>
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE ppds_num = 5 AND NOT (ppds_name = 'dup')
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter type="and">
      <condition attribute="ppds_num" operator="eq" value="5" />
      <filter>
        <condition attribute="ppds_name" operator="eq" value="dup" />
      </filter>
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num > 0 AND ppds_num2 > 0)
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter type="and">
      <condition attribute="ppds_num" operator="gt" value="0" />
      <condition attribute="ppds_num2" operator="gt" value="0" />
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num = ppds_num2)
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <attribute name="ppds_num" />
    <attribute name="ppds_num2" />
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE ppds_num = ppds_num2 OR ppds_name = 'Beta'
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <attribute name="ppds_num" />
    <attribute name="ppds_num2" />
    <filter type="or">
      <condition attribute="ppds_name" operator="eq" value="Beta" />
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE ppds_num2 IS NULL OR ppds_num = ppds_num2
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <attribute name="ppds_num" />
    <attribute name="ppds_num2" />
    <filter type="or">
      <condition attribute="ppds_num2" operator="null" />
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (NOT (ppds_num = 5))
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter>
      <condition attribute="ppds_num" operator="eq" value="5" />
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num BETWEEN 0 AND 10)
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter>
      <condition attribute="ppds_num" operator="between">
        <value>0</value>
        <value>10</value>
      </condition>
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num NOT BETWEEN 0 AND 10)
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter>
      <condition attribute="ppds_num" operator="not-between">
        <value>0</value>
        <value>10</value>
      </condition>
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num NOT IN (5, 10))
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter>
      <condition attribute="ppds_num" operator="not-in">
        <value>5</value>
        <value>10</value>
      </condition>
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num IN (5, NULL))
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter>
      <condition attribute="ppds_num" operator="in">
        <value>5</value>
        <value></value>
      </condition>
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num NOT IN (5, NULL))
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter>
      <condition attribute="ppds_num" operator="not-in">
        <value>5</value>
        <value></value>
      </condition>
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num = NULL)
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter>
      <condition attribute="ppds_num" operator="eq" value="" />
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num >= 5)
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter>
      <condition attribute="ppds_num" operator="ge" value="5" />
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num <= 5)
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter>
      <condition attribute="ppds_num" operator="le" value="5" />
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num < 5)
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter>
      <condition attribute="ppds_num" operator="lt" value="5" />
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (5 = ppds_num)
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter>
      <condition attribute="ppds_num" operator="eq" value="5" />
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num = 5 OR (ppds_num2 = 7 AND NOT ppds_name IS NULL))
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <filter type="or">
      <condition attribute="ppds_num" operator="eq" value="5" />
      <filter type="and">
        <condition attribute="ppds_num2" operator="eq" value="7" />
        <filter>
          <condition attribute="ppds_name" operator="not-null" />
        </filter>
      </filter>
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num = ppds_num2 AND ppds_name = 'dup')
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <attribute name="ppds_num" />
    <attribute name="ppds_num2" />
    <filter type="and">
      <condition attribute="ppds_name" operator="eq" value="dup" />
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num = ppds_num2 OR ppds_num2 IS NULL)
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <attribute name="ppds_num" />
    <attribute name="ppds_num2" />
    <filter type="or">
      <condition attribute="ppds_num2" operator="null" />
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num > 0 OR ppds_num = ppds_num2)
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <attribute name="ppds_num" />
    <attribute name="ppds_num2" />
    <filter type="or">
      <condition attribute="ppds_num" operator="gt" value="0" />
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE ppds_num = 5 AND (ppds_num = ppds_num2 OR ppds_name = 'Beta')
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <attribute name="ppds_num" />
    <attribute name="ppds_num2" />
    <filter type="and">
      <condition attribute="ppds_num" operator="eq" value="5" />
      <filter type="or">
        <condition attribute="ppds_name" operator="eq" value="Beta" />
      </filter>
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE (ppds_num = ppds_num2 OR ppds_name = 'Beta') OR ppds_key = 36
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <attribute name="ppds_num" />
    <attribute name="ppds_num2" />
    <filter type="or">
      <filter type="or">
        <condition attribute="ppds_name" operator="eq" value="Beta" />
      </filter>
      <condition attribute="ppds_key" operator="eq" value="36" />
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE ppds_key > 30 OR (ppds_key < 3 AND ppds_num = ppds_num2)
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <attribute name="ppds_num" />
    <attribute name="ppds_num2" />
    <filter type="or">
      <condition attribute="ppds_key" operator="gt" value="30" />
      <filter type="and">
        <condition attribute="ppds_key" operator="lt" value="3" />
      </filter>
    </filter>
  </entity>
</fetch>
### SELECT ppds_key FROM ppds_sqlp WHERE NOT (ppds_num + 1 = 6)
<fetch>
  <entity name="ppds_sqlp">
    <attribute name="ppds_key" />
    <attribute name="ppds_num" />
  </entity>
</fetch>
### SELECT accountid FROM account WHERE NOT (statecode = 1) AND modifiedon = createdon
<fetch>
  <entity name="account">
    <attribute name="accountid" />
    <attribute name="modifiedon" />
    <attribute name="createdon" />
    <filter type="and">
      <filter>
        <condition attribute="statecode" operator="eq" value="1" />
      </filter>
    </filter>
  </entity>
</fetch>
### SELECT accountid FROM account WHERE (NOT (statecode = 1) AND modifiedon = createdon) OR name = 'x'
<fetch>
  <entity name="account">
    <attribute name="accountid" />
    <attribute name="modifiedon" />
    <attribute name="createdon" />
    <filter type="or">
      <filter type="and">
        <filter>
          <condition attribute="statecode" operator="eq" value="1" />
        </filter>
      </filter>
      <condition attribute="name" operator="eq" value="x" />
    </filter>
  </entity>
</fetch>
### SELECT accountid FROM account WHERE NOT (statecode = 1 AND modifiedon = createdon)
<fetch>
  <entity name="account">
    <attribute name="accountid" />
    <attribute name="modifiedon" />
    <attribute name="createdon" />
    <filter type="and">
      <condition attribute="statecode" operator="eq" value="1" />
    </filter>
  </entity>
</fetch>
### SELECT accountid FROM account WHERE modifiedon = createdon AND NOT (statecode = 1 OR statuscode = 2)
<fetch>
  <entity name="account">
    <attribute name="accountid" />
    <attribute name="modifiedon" />
    <attribute name="createdon" />
    <filter type="and">
      <filter type="or">
        <condition attribute="statecode" operator="eq" value="1" />
        <condition attribute="statuscode" operator="eq" value="2" />
      </filter>
    </filter>
  </entity>
</fetch>
### SELECT accountid FROM account WHERE NOT (statecode = 1) AND name LIKE 'a%' ESCAPE '!'
<fetch>
  <entity name="account">
    <attribute name="accountid" />
    <filter type="and">
      <filter>
        <condition attribute="statecode" operator="eq" value="1" />
      </filter>
      <condition attribute="name" operator="begins-with" value="a" />
    </filter>
  </entity>
</fetch>
### SELECT accountid FROM account WHERE NOT (statecode = 1) AND revenue + 1 > 5
<fetch>
  <entity name="account">
    <attribute name="accountid" />
    <attribute name="revenue" />
    <filter type="and">
      <filter>
        <condition attribute="statecode" operator="eq" value="1" />
      </filter>
    </filter>
  </entity>
</fetch>
### SELECT accountid FROM account WHERE NOT (statecode = 1) AND UPPER(name) LIKE 'A%'
<fetch>
  <entity name="account">
    <attribute name="accountid" />
    <filter type="and">
      <filter>
        <condition attribute="statecode" operator="eq" value="1" />
      </filter>
    </filter>
  </entity>
</fetch>
### SELECT accountid FROM account WHERE NOT (statecode = 1) AND name IN (SELECT fullname FROM contact)
THROWS IN (SELECT ...) predicates are not supported for FetchXML transpilation.
### SELECT accountid FROM account WHERE NOT (name IS NULL) OR numberofemployees = revenue
<fetch>
  <entity name="account">
    <attribute name="accountid" />
    <attribute name="numberofemployees" />
    <attribute name="revenue" />
    <filter type="or">
      <filter>
        <condition attribute="name" operator="null" />
      </filter>
    </filter>
  </entity>
</fetch>
### SELECT accountid FROM account WHERE NOT (statecode = 1)
<fetch>
  <entity name="account">
    <attribute name="accountid" />
    <filter>
      <condition attribute="statecode" operator="eq" value="1" />
    </filter>
  </entity>
</fetch>
### SELECT accountid FROM account WHERE NOT (statecode = 1) AND statuscode = 2
<fetch>
  <entity name="account">
    <attribute name="accountid" />
    <filter type="and">
      <filter>
        <condition attribute="statecode" operator="eq" value="1" />
      </filter>
      <condition attribute="statuscode" operator="eq" value="2" />
    </filter>
  </entity>
</fetch>
### SELECT a.accountid FROM account a JOIN contact c ON c.parentcustomerid = a.accountid WHERE NOT (c.statecode = 1)
<fetch>
  <entity name="account">
    <attribute name="accountid" />
    <link-entity name="contact" from="parentcustomerid" to="accountid" link-type="inner" alias="c">
    </link-entity>
    <filter>
      <condition attribute="statecode" operator="eq" value="1" />
    </filter>
  </entity>
</fetch>
### SELECT a.accountid FROM account a JOIN contact c ON c.parentcustomerid = a.accountid WHERE NOT (a.statecode = 1) AND c.statecode = 0
<fetch>
  <entity name="account">
    <attribute name="accountid" />
    <link-entity name="contact" from="parentcustomerid" to="accountid" link-type="inner" alias="c">
    </link-entity>
    <filter type="and">
      <filter>
        <condition attribute="statecode" operator="eq" value="1" />
      </filter>
      <condition attribute="statecode" operator="eq" value="0" />
    </filter>
  </entity>
</fetch>
### SELECT accountid FROM account WHERE NOT (name LIKE 'a!%%' ESCAPE '!')
<fetch>
  <entity name="account">
    <attribute name="accountid" />
    <filter>
      <condition attribute="name" operator="begins-with" value="a!%" />
    </filter>
  </entity>
</fetch>
### SELECT accountid FROM account WHERE NOT (name LIKE 'a!%%' ESCAPE '!') AND statecode = 0
<fetch>
  <entity name="account">
    <attribute name="accountid" />
    <filter type="and">
      <filter>
        <condition attribute="name" operator="begins-with" value="a!%" />
      </filter>
      <condition attribute="statecode" operator="eq" value="0" />
    </filter>
  </entity>
</fetch>
### SELECT accountid FROM account WHERE statecode = 1 OR revenue = numberofemployees OR NOT (statuscode IN (1, 1 + 1))
<fetch>
  <entity name="account">
    <attribute name="accountid" />
    <attribute name="revenue" />
    <attribute name="numberofemployees" />
    <filter type="or">
      <filter type="or">
        <condition attribute="statecode" operator="eq" value="1" />
      </filter>
      <filter>
        <condition attribute="statuscode" operator="in">
          <value>1</value>
          <value></value>
        </condition>
      </filter>
    </filter>
  </entity>
</fetch>
### SELECT accountid FROM account WHERE (statecode = 1 OR revenue = numberofemployees OR NOT (name IN ('x', 'y' + 'z'))) AND statuscode = 2
<fetch>
  <entity name="account">
    <attribute name="accountid" />
    <attribute name="revenue" />
    <attribute name="numberofemployees" />
    <filter type="and">
      <filter type="or">
        <filter type="or">
          <condition attribute="statecode" operator="eq" value="1" />
        </filter>
        <filter>
          <condition attribute="name" operator="in">
            <value>x</value>
            <value></value>
          </condition>
        </filter>
      </filter>
      <condition attribute="statuscode" operator="eq" value="2" />
    </filter>
  </entity>
</fetch>
### SELECT c.parentcustomerid FROM contact c WHERE NOT (account.statecode = 1)
<fetch>
  <entity name="contact">
    <attribute name="parentcustomerid" />
    <filter>
      <condition attribute="statecode" operator="eq" value="1" />
    </filter>
  </entity>
</fetch>
### SELECT c.parentcustomerid FROM contact c WHERE c.parentcustomerid = account.accountid AND NOT (account.statecode = 1)
<fetch>
  <entity name="contact">
    <attribute name="parentcustomerid" />
    <attribute name="parentcustomerid" />
    <attribute name="accountid" />
    <filter type="and">
      <filter>
        <condition attribute="statecode" operator="eq" value="1" />
      </filter>
    </filter>
  </entity>
</fetch>
### SELECT accountid FROM account WHERE NOT (statecode = 1) AND accountid IN (SELECT parentcustomerid FROM contact)
THROWS IN (SELECT ...) predicates are not supported for FetchXML transpilation.
### SELECT accountid FROM account WHERE NOT (statecode = 1) AND revenue > (SELECT MAX(revenue) FROM account)
<fetch>
  <entity name="account">
    <attribute name="accountid" />
    <attribute name="revenue" />
    <filter type="and">
      <filter>
        <condition attribute="statecode" operator="eq" value="1" />
      </filter>
    </filter>
  </entity>
</fetch>
""""";

    /// <summary>
    /// The previous release's plans (<c>ExecutionPlanBuilder</c> with <c>FetchXmlGeneratorService</c> at develop e7b6896d)
    /// for statements with an IN or EXISTS subquery, a JOIN, a CTE, a UNION, another table's column, an UPDATE/DELETE with a FROM alias or whose target is not its FROM table, or a NOT beside a condition that is not sent exactly: <c>### statement</c>, then the FetchXML of each scan and
    /// <c>CLIENT type</c> for each client filter, in plan-tree order.
    /// </summary>
    public const string Plans = """""
### DELETE FROM account WHERE accountid IN (SELECT c.parentcustomerid FROM contact c WHERE NOT (account.statecode = 1))
<fetch><entity name="account"><attribute name="accountid" /></entity></fetch>
<fetch><entity name="contact"><attribute name="parentcustomerid" /><filter><condition attribute="statecode" operator="eq" value="1" /></filter></entity></fetch>
### UPDATE account SET name = 'x' WHERE accountid IN (SELECT c.parentcustomerid FROM contact c WHERE NOT (account.statecode = 1))
<fetch><entity name="account"><attribute name="accountid" /></entity></fetch>
<fetch><entity name="contact"><attribute name="parentcustomerid" /><filter><condition attribute="statecode" operator="eq" value="1" /></filter></entity></fetch>
### SELECT accountid FROM account WHERE accountid IN (SELECT c.parentcustomerid FROM contact c WHERE NOT (account.statecode = 1))
<fetch><entity name="account"><attribute name="accountid" /></entity></fetch>
<fetch><entity name="contact"><attribute name="parentcustomerid" /><filter><condition attribute="statecode" operator="eq" value="1" /></filter></entity></fetch>
### DELETE FROM account WHERE EXISTS (SELECT 1 FROM contact c WHERE c.parentcustomerid = account.accountid AND NOT (account.statecode = 1))
<fetch><entity name="account"><attribute name="accountid" /></entity></fetch>
CLIENT Microsoft.SqlServer.TransactSql.ScriptDom.BooleanComparisonExpression
<fetch><entity name="contact"><attribute name="parentcustomerid" /><attribute name="accountid" /><filter type="and"><filter><condition attribute="statecode" operator="eq" value="1" /></filter></filter></entity></fetch>
### UPDATE account SET name = 'x' WHERE EXISTS (SELECT 1 FROM contact c WHERE c.parentcustomerid = account.accountid AND NOT (account.statecode = 1))
<fetch><entity name="account"><attribute name="accountid" /></entity></fetch>
CLIENT Microsoft.SqlServer.TransactSql.ScriptDom.BooleanComparisonExpression
<fetch><entity name="contact"><attribute name="parentcustomerid" /><attribute name="accountid" /><filter type="and"><filter><condition attribute="statecode" operator="eq" value="1" /></filter></filter></entity></fetch>
### SELECT accountid FROM account WHERE EXISTS (SELECT 1 FROM contact c WHERE c.parentcustomerid = account.accountid AND NOT (account.statecode = 1))
<fetch><entity name="account"><attribute name="accountid" /></entity></fetch>
CLIENT Microsoft.SqlServer.TransactSql.ScriptDom.BooleanComparisonExpression
<fetch><entity name="contact"><attribute name="parentcustomerid" /><attribute name="accountid" /><filter type="and"><filter><condition attribute="statecode" operator="eq" value="1" /></filter></filter></entity></fetch>
### DELETE FROM account WHERE NOT EXISTS (SELECT 1 FROM contact c WHERE c.parentcustomerid = account.accountid AND NOT (account.statecode = 1))
<fetch><entity name="account"><attribute name="accountid" /></entity></fetch>
CLIENT Microsoft.SqlServer.TransactSql.ScriptDom.BooleanComparisonExpression
<fetch><entity name="contact"><attribute name="parentcustomerid" /><attribute name="accountid" /><filter type="and"><filter><condition attribute="statecode" operator="eq" value="1" /></filter></filter></entity></fetch>
### UPDATE account SET name = 'x' WHERE NOT EXISTS (SELECT 1 FROM contact c WHERE c.parentcustomerid = account.accountid AND NOT (account.statecode = 1))
<fetch><entity name="account"><attribute name="accountid" /></entity></fetch>
CLIENT Microsoft.SqlServer.TransactSql.ScriptDom.BooleanComparisonExpression
<fetch><entity name="contact"><attribute name="parentcustomerid" /><attribute name="accountid" /><filter type="and"><filter><condition attribute="statecode" operator="eq" value="1" /></filter></filter></entity></fetch>
### SELECT accountid FROM account WHERE NOT EXISTS (SELECT 1 FROM contact c WHERE c.parentcustomerid = account.accountid AND NOT (account.statecode = 1))
<fetch><entity name="account"><attribute name="accountid" /></entity></fetch>
CLIENT Microsoft.SqlServer.TransactSql.ScriptDom.BooleanComparisonExpression
<fetch><entity name="contact"><attribute name="parentcustomerid" /><attribute name="accountid" /><filter type="and"><filter><condition attribute="statecode" operator="eq" value="1" /></filter></filter></entity></fetch>
### DELETE account FROM account JOIN contact c ON c.parentcustomerid = account.accountid WHERE NOT (account.revenue = account.numberofemployees)
CLIENT Microsoft.SqlServer.TransactSql.ScriptDom.BooleanNotExpression
<fetch><entity name="account"><attribute name="accountid" /><attribute name="revenue" /><attribute name="numberofemployees" /><link-entity name="contact" from="parentcustomerid" to="accountid" link-type="inner" alias="c"></link-entity></entity></fetch>
### SELECT a.accountid FROM account a JOIN contact c ON c.parentcustomerid = a.accountid WHERE NOT (a.revenue = a.numberofemployees)
CLIENT Microsoft.SqlServer.TransactSql.ScriptDom.BooleanNotExpression
<fetch><entity name="account"><attribute name="accountid" /><attribute name="revenue" /><attribute name="numberofemployees" /><link-entity name="contact" from="parentcustomerid" to="accountid" link-type="inner" alias="c"></link-entity></entity></fetch>
### DELETE account FROM contact WHERE NOT (statecode = 1)
<fetch><entity name="contact"><attribute name="accountid" /><filter><condition attribute="statecode" operator="eq" value="1" /></filter></entity></fetch>
### UPDATE account SET name = 'x' FROM contact WHERE NOT (statecode = 1)
<fetch><entity name="contact"><attribute name="accountid" /><filter><condition attribute="statecode" operator="eq" value="1" /></filter></entity></fetch>
### WITH x AS (SELECT accountid, statecode FROM account WHERE NOT (statecode = 1)) SELECT accountid FROM x
<fetch><entity name="x"><attribute name="accountid" /></entity></fetch>
### SELECT accountid FROM account WHERE NOT (statecode = 1) UNION SELECT contactid FROM contact WHERE NOT (statecode = 1)
<fetch><entity name="account"><attribute name="accountid" /><filter><condition attribute="statecode" operator="eq" value="1" /></filter></entity></fetch>
<fetch><entity name="contact"><attribute name="contactid" /><filter><condition attribute="statecode" operator="eq" value="1" /></filter></entity></fetch>
### SELECT accountid FROM account WHERE NOT (contact.statecode = 1)
<fetch><entity name="account"><attribute name="accountid" /><filter><condition attribute="statecode" operator="eq" value="1" /></filter></entity></fetch>
### SELECT accountid FROM account WHERE NOT (statecode = 1) AND accountid IN (SELECT parentcustomerid FROM contact)
<fetch><entity name="account"><attribute name="accountid" /><filter><condition attribute="statecode" operator="eq" value="1" /></filter></entity></fetch>
<fetch><entity name="contact"><attribute name="parentcustomerid" /></entity></fetch>
### DELETE account FROM contact AS account WHERE NOT (statecode = 1)
<fetch><entity name="contact"><attribute name="accountid" /><filter><condition attribute="statecode" operator="eq" value="1" /></filter></entity></fetch>
### UPDATE account SET name = 'x' FROM opportunity AS account WHERE NOT (statecode = 1)
<fetch><entity name="opportunity"><attribute name="accountid" /><filter><condition attribute="statecode" operator="eq" value="1" /></filter></entity></fetch>
### DELETE a FROM account AS a WHERE NOT (statecode = 1)
<fetch><entity name="account"><attribute name="aid" /><filter><condition attribute="statecode" operator="eq" value="1" /></filter></entity></fetch>
### DELETE FROM account WHERE NOT (statecode = 1) AND name + 'x' LIKE 'ax'
<fetch><entity name="account"><attribute name="accountid" /><filter type="and"><filter><condition attribute="statecode" operator="eq" value="1" /></filter></filter></entity></fetch>
### DELETE FROM account WHERE NOT (statecode = 1) AND name + 'x' IN ('ax', 'bx')
<fetch><entity name="account"><attribute name="accountid" /><filter type="and"><filter><condition attribute="statecode" operator="eq" value="1" /></filter></filter></entity></fetch>
### DELETE FROM account WHERE NOT (statecode = 1) AND name + 'x' IS NULL
<fetch><entity name="account"><attribute name="accountid" /><filter type="and"><filter><condition attribute="statecode" operator="eq" value="1" /></filter></filter></entity></fetch>
### DELETE FROM account WHERE NOT (statecode = 1) AND revenue + 1 BETWEEN 1 AND 5
<fetch><entity name="account"><attribute name="accountid" /><filter type="and"><filter><condition attribute="statecode" operator="eq" value="1" /></filter></filter></entity></fetch>
### DELETE FROM account WHERE NOT (statecode = 1) AND name LIKE 'a!%%' ESCAPE '!'
<fetch><entity name="account"><attribute name="accountid" /><filter type="and"><filter><condition attribute="statecode" operator="eq" value="1" /></filter><condition attribute="name" operator="begins-with" value="a!%" /></filter></entity></fetch>
""""";

    /// <summary>
    /// Plans that get the NOT rewrite: an UPDATE or DELETE with no FROM clause.
    /// Generated with this change's plan builder (same format as <see cref="Plans"/>).
    /// </summary>
    public const string RewrittenPlans = """""
### DELETE FROM account WHERE NOT (statecode = 1)
<fetch><entity name="account"><attribute name="accountid" /><filter type="and"><condition attribute="statecode" operator="ne" value="1" /><condition attribute="statecode" operator="not-null" /></filter></entity></fetch>
### UPDATE account SET name = 'x' WHERE NOT (statecode = 1)
<fetch><entity name="account"><attribute name="accountid" /><filter type="and"><condition attribute="statecode" operator="ne" value="1" /><condition attribute="statecode" operator="not-null" /></filter></entity></fetch>
""""";
}
