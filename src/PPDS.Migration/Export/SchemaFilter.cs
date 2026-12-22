using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using PPDS.Migration.Models;

namespace PPDS.Migration.Export
{
    /// <summary>
    /// Reads the filter of a table in the schema: one or more FetchXML filter elements, or a complete fetch query on
    /// that table. A filter that cannot be applied exactly is refused, because leaving any of it out exports other
    /// records than the schema asks for (#47).
    /// </summary>
    internal static class SchemaFilter
    {
        private static readonly Regex ColumnName = new("^[a-z][a-z0-9_]*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // None of these changes which records the query returns.
        private static readonly HashSet<string> FetchAttributes = new(StringComparer.Ordinal)
            { "version", "mapping", "output-format", "distinct", "no-lock", "returntotalrecordcount", "latematerialize", "savedqueryid" };
        private static readonly HashSet<string> ConditionAttributes = new(StringComparer.Ordinal)
            { "attribute", "operator", "value", "valueof", "uiname", "uitype", "uihidden" };
        private static readonly HashSet<string> OperatorsWithValueList = new(StringComparer.Ordinal)
            { "in", "not-in", "between", "not-between", "contain-values", "not-contain-values" };

        /// <summary>The filter elements to add to the export query. Empty only when the schema has no filter.</summary>
        /// <exception cref="InvalidOperationException">The filter cannot be applied. The message names the table.</exception>
        public static IReadOnlyList<XElement> Read(EntitySchema entity)
        {
            if (entity.FetchXmlFilter == null)
                return Array.Empty<XElement>();

            var table = entity.LogicalName;
            var content = Parse(table, entity.FetchXmlFilter).Elements().ToList();
            if (content.Count == 0)
                throw Refused(table, "it is empty. Remove the filter element to export every record");

            var filters = content.Count == 1 && content[0].Name == "fetch" ? FiltersOfFetch(table, content[0]) : content;
            foreach (var filter in filters)
            {
                if (filter.Name != "filter")
                    throw Refused(table, $"<{filter.Name.LocalName}> is not supported. Give FetchXML filter elements, or one complete fetch query on '{table}'");
                CheckFilter(table, filter);
            }

            return filters;
        }

        private static XElement Parse(string table, string text)
        {
            XElement root;
            try
            {
                using var source = new StringReader($"<root>{text}</root>");
                using var reader = XmlReader.Create(source, new XmlReaderSettings
                    { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true });
                root = XDocument.Load(reader).Root!;
            }
            catch (XmlException)
            {
                throw Refused(table, "it is not valid XML");
            }

            foreach (var element in root.DescendantsAndSelf())
            {
                if (element.Name.Namespace != XNamespace.None)
                    throw Refused(table, $"<{element.Name.LocalName}> has an XML namespace");
                if (element.Name != "value" && element.Nodes().Any(node => node is not XElement && !(node is XText text && string.IsNullOrWhiteSpace(text.Value))))
                    throw Refused(table, "it has text that is not part of a condition");
            }

            return root;
        }

        private static List<XElement> FiltersOfFetch(string table, XElement fetch)
        {
            var setting = fetch.Attributes().FirstOrDefault(attribute => !FetchAttributes.Contains(attribute.Name.LocalName));
            if (setting != null)
                throw Refused(table, $"the '{setting.Name.LocalName}' setting on <fetch> is not supported");

            var entities = fetch.Elements().ToList();
            if (entities.Count != 1 || entities[0].Name != "entity")
                throw Refused(table, "<fetch> must contain one <entity> and nothing else");

            var name = (string?)entities[0].Attribute("name");
            if (!string.Equals(name, table, StringComparison.OrdinalIgnoreCase))
                throw Refused(table, $"its query is on table '{name}'");

            // The columns come from the schema, and the order does not change which records are exported.
            var filters = entities[0].Elements()
                .Where(element => element.Name != "attribute" && element.Name != "all-attributes" && element.Name != "order").ToList();
            if (filters.Count == 0)
                throw Refused(table, "its query has no conditions. Remove the filter element to export every record");
            return filters;
        }

        private static void CheckFilter(string table, XElement filter)
        {
            var type = (string?)filter.Attribute("type");
            if (type is not (null or "and" or "or"))
                throw Refused(table, $"'{type}' is not a filter type. Use 'and' or 'or'");
            CheckAttributes(table, filter, name => name is "type" or "hint");
            if (!filter.HasElements)
                throw Refused(table, "it has a <filter> without conditions");

            foreach (var child in filter.Elements())
            {
                if (child.Name == "filter")
                    CheckFilter(table, child);
                else if (child.Name == "condition")
                    CheckCondition(table, child);
                else
                    throw Refused(table, $"<{child.Name.LocalName}> is not supported in a <filter>");
            }
        }

        private static void CheckCondition(string table, XElement condition)
        {
            var column = (string?)condition.Attribute("attribute");
            var @operator = (string?)condition.Attribute("operator");
            if (string.IsNullOrEmpty(column) || !ColumnName.IsMatch(column))
                throw Refused(table, "it has a condition without a valid column name in 'attribute'");
            if (string.IsNullOrWhiteSpace(@operator))
                throw Refused(table, $"the condition on '{column}' has no operator");
            CheckAttributes(table, condition, ConditionAttributes.Contains);

            var sources = (condition.Attribute("value") != null ? 1 : 0) + (condition.Attribute("valueof") != null ? 1 : 0) + (condition.HasElements ? 1 : 0);
            if (sources > 1)
                throw Refused(table, $"the condition on '{column}' gives its value in more than one way");
            if (sources == 0 && OperatorsWithValueList.Contains(@operator))
                throw Refused(table, $"the condition on '{column}' has no values for '{@operator}'");

            foreach (var value in condition.Elements())
            {
                if (value.Name != "value" || value.HasElements)
                    throw Refused(table, $"the condition on '{column}' can contain only <value> elements with text");
                CheckAttributes(table, value, name => name is "uiname" or "uitype");
            }
        }

        private static void CheckAttributes(string table, XElement element, Func<string, bool> isSupported)
        {
            var other = element.Attributes().FirstOrDefault(attribute => !isSupported(attribute.Name.LocalName));
            if (other != null)
                throw Refused(table, $"'{other.Name.LocalName}' on <{element.Name.LocalName}> is not supported");
        }

        private static InvalidOperationException Refused(string table, string reason)
            => new($"The schema filter of table '{table}' cannot be used: {reason}. Nothing was exported.");
    }
}
