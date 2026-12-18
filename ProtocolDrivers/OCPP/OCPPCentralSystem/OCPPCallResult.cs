namespace OCPPCentralSystem
{
    using Newtonsoft.Json.Linq;

    /// <summary>
    /// The outcome of a CALL sent by the central system: the payload of the CALLRESULT, the error
    /// code and description of a CALLERROR, or a local failure such as a timeout.
    /// </summary>
    public sealed class OCPPCallResult
    {
        public bool IsSuccess { get; private init; }

        /// <summary>The CALLRESULT payload as JSON text.</summary>
        public string Payload { get; private init; }

        /// <summary>The OCPP-J error code of a CALLERROR, or <c>null</c> for a local failure.</summary>
        public string ErrorCode { get; private init; }

        public string ErrorDescription { get; private init; }

        public static OCPPCallResult Succeeded(string payload) => new() { IsSuccess = true, Payload = payload };

        public static OCPPCallResult CallError(string errorCode, string errorDescription) => new() { ErrorCode = errorCode, ErrorDescription = errorDescription };

        public static OCPPCallResult Failed(string reason) => new() { ErrorDescription = reason };

        public override string ToString()
        {
            if (IsSuccess)
            {
                return Payload;
            }

            return string.IsNullOrEmpty(ErrorCode) ? ErrorDescription : $"{ErrorCode}: {ErrorDescription}";
        }
    }

    /// <summary>
    /// A request of the central system: the OCPP action name and its payload.
    /// </summary>
    public sealed class OCPPRequest
    {
        public OCPPRequest(string action, JObject payload)
        {
            Action = action;
            Payload = payload;
        }

        public string Action { get; }

        public JObject Payload { get; }
    }
}
