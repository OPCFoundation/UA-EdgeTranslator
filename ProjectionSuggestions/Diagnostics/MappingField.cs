namespace Opc.Ua.Edge.Translator.Diagnostics
{
    /// <summary>A field a WoT property can be mapped onto: a structure field or an ObjectType's variable.</summary>
    public sealed record MappingField(string Name, string Path, string DataType);
}
