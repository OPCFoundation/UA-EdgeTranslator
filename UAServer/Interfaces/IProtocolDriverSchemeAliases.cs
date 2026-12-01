namespace Opc.Ua.Edge.Translator.Interfaces
{
    using System.Collections.Generic;

    /// <summary>
    /// Optional contract for drivers that still accept legacy URI schemes besides
    /// <see cref="IProtocolDriver.Scheme"/>, so that existing Thing Descriptions keep working
    /// after a binding renamed its scheme (for example <c>opc.da</c> to <c>opcda</c>).
    /// </summary>
    public interface IProtocolDriverSchemeAliases
    {
        IReadOnlyList<string> SchemeAliases { get; }
    }
}