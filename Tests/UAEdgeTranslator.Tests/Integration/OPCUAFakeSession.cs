namespace Opc.Ua.Edge.Translator.Tests.Integration
{
    using Opc.Ua.Client;
    using System;
    using System.Reflection;
    using System.Runtime.ExceptionServices;
    using System.Threading.Tasks;

    /// <summary>
    /// An <see cref="ISession"/> that answers the service calls a test overrides and passes
    /// every other member through to a real session, so the OPC UA driver can be shown
    /// server responses (continuation points, bad statuses, odd values) that a real
    /// server does not produce on demand.
    /// </summary>
    public class OPCUAFakeSession : DispatchProxy
    {
        /// <summary>Returned by an override to let the real session handle the call.</summary>
        public static readonly object PassThrough = new();

        private ISession _inner;
        private Func<string, object[], object> _override;

        public static ISession Wrap(ISession inner, Func<string, object[], object> handler)
        {
            ISession proxy = Create<ISession, OPCUAFakeSession>();
            OPCUAFakeSession fake = (OPCUAFakeSession)(object)proxy;
            fake._inner = inner;
            fake._override = handler;
            return proxy;
        }

        protected override object Invoke(MethodInfo targetMethod, object[] args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);

            object result = _override(targetMethod.Name, args);
            if (!ReferenceEquals(result, PassThrough))
            {
                return AsReturnType(targetMethod.ReturnType, result);
            }

            try
            {
                return targetMethod.Invoke(_inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        private static object AsReturnType(Type returnType, object result)
        {
            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(ValueTask<>))
            {
                return Activator.CreateInstance(returnType, result);
            }

            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                return typeof(Task).GetMethod(nameof(Task.FromResult))!
                    .MakeGenericMethod(returnType.GetGenericArguments()[0])
                    .Invoke(null, new[] { result });
            }

            return result;
        }
    }
}
