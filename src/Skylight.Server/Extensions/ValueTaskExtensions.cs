using System.Runtime.CompilerServices;

namespace Skylight.Server.Extensions;

internal static class ValueTaskExtensions
{
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static void Wait(this ValueTask task)
	{
		if (!task.IsCompletedSuccessfully)
		{
			task.AsTask().GetAwaiter().GetResult();
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static T Wait<T>(this ValueTask<T> task)
		=> !task.IsCompletedSuccessfully
			? task.AsTask().GetAwaiter().GetResult()
			: task.Result;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static async ValueTask<T> ResultOrDefault<T>(this ValueTask<T> task, T defaultValue)
	{
		try
		{
			return await task.ConfigureAwait(false);
		}
		catch
		{
			return defaultValue;
		}
	}
}
