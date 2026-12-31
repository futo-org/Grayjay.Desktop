namespace Grayjay.ClientServer.Sabr
{
    public class SabrException : IOException
    {
        public SabrException(string message, Exception? cause = null) : base(message, cause) { }
    }

    public class SabrBlockedException : SabrException
    {
        public SabrBlockedException(string message) : base(message) { }
    }

    public class SabrAttestationException : SabrBlockedException
    {
        public SabrAttestationException() : base("po token rejected (attestation required)") { }
    }

    public class SabrReloadRequiredException : SabrException
    {
        public byte[] Context { get; }
        public SabrReloadRequiredException(string message, byte[]? context = null) : base(message) { Context = context ?? Array.Empty<byte>(); }
    }

    public class SabrFormatSubstitutedException : SabrException
    {
        public SabrFormatSubstitutedException(string message) : base(message) { }
    }

    public class CastSupersededException : Exception
    {
        public CastSupersededException(string message) : base(message) { }
    }
}
