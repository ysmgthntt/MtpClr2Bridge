using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace MtpClr2Bridge.XunitV1.Protocol;

public static class BridgeMessageSerializer
{
    public static string Serialize(BridgeMessage message)
    {
        if (message == null)
        {
            throw new ArgumentNullException(nameof(message));
        }

        XElement root = new XElement("msg", new XAttribute("kind", message.Kind));

        switch (message)
        {
            case DiscoverRequestMessage m:
                AddChild(root, "assemblyPath", m.AssemblyPath);
                AddOptionalChild(root, "configPath", m.ConfigPath);
                break;

            case RunRequestMessage m:
                AddChild(root, "assemblyPath", m.AssemblyPath);
                AddOptionalChild(root, "configPath", m.ConfigPath);
                XElement idsElement = new XElement("selectedTestIds");
                foreach (string id in m.SelectedTestIds)
                {
                    AddChild(idsElement, "id", id);
                }

                root.Add(idsElement);
                break;

            case ShutdownRequestMessage:
                break;

            case TestDiscoveredMessage m:
                AddChild(root, "id", m.Id);
                AddChild(root, "typeName", m.TypeName);
                AddChild(root, "methodName", m.MethodName);
                AddChild(root, "displayName", m.DisplayName);
                XElement traitsElement = new XElement("traits");
                foreach (TestTrait trait in m.Traits)
                {
                    traitsElement.Add(new XElement(
                        "trait",
                        new XAttribute("key", SanitizeXml(trait.Key)),
                        new XAttribute("value", SanitizeXml(trait.Value))));
                }

                root.Add(traitsElement);
                break;

            case DiscoveryCompletedMessage m:
                AddChild(root, "totalCount", m.TotalCount.ToString(CultureInfo.InvariantCulture));
                AddOptionalChild(root, "errorMessage", m.ErrorMessage);
                break;

            case TestStartingMessage m:
                AddChild(root, "id", m.Id);
                AddChild(root, "typeName", m.TypeName);
                AddChild(root, "methodName", m.MethodName);
                AddChild(root, "displayName", m.DisplayName);
                break;

            case TestPassedMessage m:
                AddChild(root, "id", m.Id);
                AddChild(root, "typeName", m.TypeName);
                AddChild(root, "methodName", m.MethodName);
                AddChild(root, "displayName", m.DisplayName);
                AddChild(root, "durationSeconds", m.DurationSeconds.ToString("R", CultureInfo.InvariantCulture));
                AddOptionalChild(root, "output", m.Output);
                break;

            case TestFailedMessage m:
                AddChild(root, "id", m.Id);
                AddChild(root, "typeName", m.TypeName);
                AddChild(root, "methodName", m.MethodName);
                AddChild(root, "displayName", m.DisplayName);
                AddChild(root, "durationSeconds", m.DurationSeconds.ToString("R", CultureInfo.InvariantCulture));
                AddOptionalChild(root, "exceptionType", m.ExceptionType);
                AddOptionalChild(root, "message", m.Message);
                AddOptionalChild(root, "stackTrace", m.StackTrace);
                AddOptionalChild(root, "output", m.Output);
                break;

            case TestSkippedMessage m:
                AddChild(root, "id", m.Id);
                AddChild(root, "typeName", m.TypeName);
                AddChild(root, "methodName", m.MethodName);
                AddChild(root, "displayName", m.DisplayName);
                AddOptionalChild(root, "reason", m.Reason);
                break;

            case RunCompletedMessage m:
                AddChild(root, "totalCount", m.TotalCount.ToString(CultureInfo.InvariantCulture));
                AddChild(root, "passedCount", m.PassedCount.ToString(CultureInfo.InvariantCulture));
                AddChild(root, "failedCount", m.FailedCount.ToString(CultureInfo.InvariantCulture));
                AddChild(root, "skippedCount", m.SkippedCount.ToString(CultureInfo.InvariantCulture));
                AddOptionalChild(root, "errorMessage", m.ErrorMessage);
                break;

            case ErrorMessage m:
                AddChild(root, "message", m.Message);
                AddOptionalChild(root, "details", m.Details);
                break;

            default:
                throw new NotSupportedException("Unsupported message type: " + message.GetType().FullName);
        }

        return root.ToString(SaveOptions.DisableFormatting);

        static void AddChild(XElement parent, string name, string value)
        {
            parent.Add(new XElement(name, SanitizeXml(value)));
        }

        static void AddOptionalChild(XElement parent, string name, string? value)
        {
            if (value != null)
            {
                parent.Add(new XElement(name, SanitizeXml(value)));
            }
        }

        static string SanitizeXml(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            StringBuilder? builder = null;
            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                bool isValid = ch == 0x9 || ch == 0xA || ch == 0xD || (ch >= 0x20 && ch <= 0xD7FF) || (ch >= 0xE000 && ch <= 0xFFFD);
                if (!isValid)
                {
                    builder ??= new StringBuilder(value, 0, i, value.Length);
                    builder.Append('\uFFFD');
                }
                else if (builder != null)
                {
                    builder.Append(ch);
                }
            }

            return builder != null ? builder.ToString() : value;
        }
    }

    public static BridgeMessage Deserialize(string xml)
    {
        if (string.IsNullOrEmpty(xml))
        {
            throw new ArgumentException("Message payload cannot be empty.", nameof(xml));
        }

        XElement root = XElement.Parse(xml, LoadOptions.PreserveWhitespace);
        string? kind = root.Attribute("kind")?.Value;

        switch (kind)
        {
            case DiscoverRequestMessage.MessageKind:
                return new DiscoverRequestMessage(
                    GetRequiredChild(root, "assemblyPath"),
                    GetOptionalChild(root, "configPath"));

            case RunRequestMessage.MessageKind:
                List<string> ids = new List<string>();
                XElement? idsElement = root.Element("selectedTestIds");
                if (idsElement != null)
                {
                    foreach (XElement idElement in idsElement.Elements("id"))
                    {
                        ids.Add(idElement.Value);
                    }
                }

                return new RunRequestMessage(
                    GetRequiredChild(root, "assemblyPath"),
                    GetOptionalChild(root, "configPath"),
                    ids);

            case ShutdownRequestMessage.MessageKind:
                return new ShutdownRequestMessage();

            case TestDiscoveredMessage.MessageKind:
                List<TestTrait> traits = new List<TestTrait>();
                XElement? traitsElement = root.Element("traits");
                if (traitsElement != null)
                {
                    foreach (XElement traitElement in traitsElement.Elements("trait"))
                    {
                        string key = traitElement.Attribute("key")?.Value ?? string.Empty;
                        string val = traitElement.Attribute("value")?.Value ?? string.Empty;
                        traits.Add(new TestTrait(key, val));
                    }
                }

                return new TestDiscoveredMessage(
                    GetRequiredChild(root, "id"),
                    GetRequiredChild(root, "typeName"),
                    GetRequiredChild(root, "methodName"),
                    GetRequiredChild(root, "displayName"),
                    traits);

            case DiscoveryCompletedMessage.MessageKind:
                return new DiscoveryCompletedMessage(
                    GetInt32(root, "totalCount"),
                    GetOptionalChild(root, "errorMessage"));

            case TestStartingMessage.MessageKind:
                return new TestStartingMessage(
                    GetRequiredChild(root, "id"),
                    GetRequiredChild(root, "typeName"),
                    GetRequiredChild(root, "methodName"),
                    GetRequiredChild(root, "displayName"));

            case TestPassedMessage.MessageKind:
                return new TestPassedMessage(
                    GetRequiredChild(root, "id"),
                    GetRequiredChild(root, "typeName"),
                    GetRequiredChild(root, "methodName"),
                    GetRequiredChild(root, "displayName"),
                    GetDouble(root, "durationSeconds"),
                    GetOptionalChild(root, "output"));

            case TestFailedMessage.MessageKind:
                return new TestFailedMessage(
                    GetRequiredChild(root, "id"),
                    GetRequiredChild(root, "typeName"),
                    GetRequiredChild(root, "methodName"),
                    GetRequiredChild(root, "displayName"),
                    GetDouble(root, "durationSeconds"),
                    GetOptionalChild(root, "exceptionType"),
                    GetOptionalChild(root, "message"),
                    GetOptionalChild(root, "stackTrace"),
                    GetOptionalChild(root, "output"));

            case TestSkippedMessage.MessageKind:
                return new TestSkippedMessage(
                    GetRequiredChild(root, "id"),
                    GetRequiredChild(root, "typeName"),
                    GetRequiredChild(root, "methodName"),
                    GetRequiredChild(root, "displayName"),
                    GetOptionalChild(root, "reason"));

            case RunCompletedMessage.MessageKind:
                return new RunCompletedMessage(
                    GetInt32(root, "totalCount"),
                    GetInt32(root, "passedCount"),
                    GetInt32(root, "failedCount"),
                    GetInt32(root, "skippedCount"),
                    GetOptionalChild(root, "errorMessage"));

            case ErrorMessage.MessageKind:
                return new ErrorMessage(
                    GetRequiredChild(root, "message"),
                    GetOptionalChild(root, "details"));

            default:
                throw new InvalidOperationException("Unknown bridge message kind: " + (kind ?? "<null>"));
        }

        static string GetRequiredChild(XElement parent, string name)
        {
            XElement? element = parent.Element(name);
            return element != null ? element.Value : string.Empty;
        }

        static string? GetOptionalChild(XElement parent, string name)
        {
            XElement? element = parent.Element(name);
            return element?.Value;
        }

        static int GetInt32(XElement parent, string name)
        {
            string value = GetRequiredChild(parent, name);
            return int.Parse(value, CultureInfo.InvariantCulture);
        }

        static double GetDouble(XElement parent, string name)
        {
            string value = GetRequiredChild(parent, name);
            return double.Parse(value, CultureInfo.InvariantCulture);
        }
    }
}
