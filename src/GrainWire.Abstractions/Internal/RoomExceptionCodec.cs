using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orleans.Serialization;
using Orleans.Serialization.Buffers;
using Orleans.Serialization.Codecs;
using Orleans.Serialization.Serializers;
using Orleans.Serialization.WireProtocol;

namespace GrainWire.Internal;

/// <summary>
/// Lets the exceptions of GrainWire's rooms cross a grain call: without a codec, the caller of a room's own grain method
/// gets Orleans' <see cref="CodecNotFoundException"/> in their place.
/// </summary>
/// <remarks>
/// It writes them as Orleans writes the exceptions of .NET, a form that every process can read, and not in one of their own
/// (<c>[GenerateSerializer]</c>), which a silo of 0.1.0-preview.2 or earlier cannot: that fails there, and can hold up the
/// messages behind it. The form has an exception's type, message, stack trace, inner exception and
/// <see cref="Exception.Data"/>, and nothing else, so an exception that says more keeps it in its data.
/// </remarks>
/// <param name="exceptions">Orleans' codec, which writes and reads them.</param>
internal sealed class RoomExceptionCodec(ExceptionCodec exceptions) : IGeneralizedCodec
{
    private const string LeftKey = "GrainWire.LeftItsRoom";

    /// <summary>Lets Orleans find the codec: what needs it is the process that sends an exception, or passes one on.</summary>
    public static void Register(IServiceCollection services) =>
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IGeneralizedCodec, RoomExceptionCodec>());

    /// <summary>
    /// Notes that a rejection or an unknown command goes to the caller of a grain method. What it says of the state holds
    /// for the room that threw it, and not for a room that called that one.
    /// </summary>
    /// <param name="failure">What the caller gets.</param>
    public static void LeftItsRoom(Exception failure)
    {
        if (failure is RoomRejectedException or RoomUnknownCommandException && !HasLeftItsRoom(failure))
        {
            failure.Data[LeftKey] = true;
        }
    }

    /// <summary>Whether <paramref name="failure"/> was noted by <see cref="LeftItsRoom"/>.</summary>
    public static bool HasLeftItsRoom(Exception failure) => failure.Data[LeftKey] is true;

    /// <inheritdoc />
    public bool IsSupportedType(Type type) =>
        type.Namespace is "GrainWire" or "GrainWire.Rules" && typeof(Exception).IsAssignableFrom(type);

    /// <inheritdoc />
    public void WriteField<TBufferWriter>(ref Writer<TBufferWriter> writer, uint fieldIdDelta, [AllowNull] Type expectedType, [AllowNull] object value)
        where TBufferWriter : IBufferWriter<byte>
    {
        if (value is Exception exception)
        {
            LeftItsRoom(exception);
        }

        exceptions.WriteField(ref writer, fieldIdDelta, expectedType, value);
    }

    /// <inheritdoc />
    [return: MaybeNull]
    public object ReadValue<TInput>(ref Reader<TInput> reader, Field field) => ((IFieldCodec)exceptions).ReadValue(ref reader, field);
}
