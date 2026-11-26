using Skylight.API.Game.Rooms;
using Skylight.Server.Extensions;

namespace Skylight.Server.Game.Rooms.Scheduler;

internal sealed class RoomSynchronizationContext : SynchronizationContext
{
	private readonly RoomTaskScheduler roomScheduler;

	internal RoomSynchronizationContext(RoomTaskScheduler roomScheduler)
	{
		this.roomScheduler = roomScheduler;
	}

	public override void Post(SendOrPostCallback d, object? state) => this.roomScheduler.PostTask(new WrappedSendOrPostCallback(d, state));
	public override void Send(SendOrPostCallback d, object? state) => this.roomScheduler.PostTaskAsync(new WrappedSendOrPostCallback(d, state)).Wait();

	public override RoomSynchronizationContext CreateCopy() => new(this.roomScheduler);

	private readonly struct WrappedSendOrPostCallback(SendOrPostCallback callback, object? state) : IRoomTask
	{
		public void Execute(IRoom room) => callback(state);
	}
}
