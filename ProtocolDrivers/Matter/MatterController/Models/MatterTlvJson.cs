namespace Matter.Core
{
    using Newtonsoft.Json.Linq;
    using System;
    using System.Globalization;

    /// <summary>
    /// Decodes Matter TLV elements into JSON: structures become objects whose member names are the
    /// context tags of their fields, arrays and lists become arrays, octet strings become base64.
    /// </summary>
    public static class MatterTlvJson
    {
        public static JToken ReadElement(MatterTLV tlv, int? tag)
        {
            switch (tlv.PeekElementType())
            {
                case (byte)ElementType.Structure:
                    JObject structure = new();
                    tlv.OpenStructure(tag);
                    while (!tlv.IsEndContainerNext())
                    {
                        int? memberTag = tlv.PeekTagNumber();
                        string name = (memberTag ?? structure.Count).ToString(CultureInfo.InvariantCulture);
                        structure[name] = ReadElement(tlv, memberTag);
                    }

                    tlv.CloseContainer();
                    return structure;

                case (byte)ElementType.Array:
                    tlv.OpenArray(tag);
                    return ReadElements(tlv);

                case (byte)ElementType.List:
                    tlv.OpenList(tag);
                    return ReadElements(tlv);

                default:
                    return tlv.GetObject(tag) switch
                    {
                        null => JValue.CreateNull(),
                        byte[] bytes => new JValue(Convert.ToBase64String(bytes)),
                        object value => new JValue(value),
                    };
            }
        }

        private static JArray ReadElements(MatterTLV tlv)
        {
            JArray elements = new();
            while (!tlv.IsEndContainerNext())
            {
                elements.Add(ReadElement(tlv, tlv.PeekTagNumber()));
            }

            tlv.CloseContainer();
            return elements;
        }
    }
}
