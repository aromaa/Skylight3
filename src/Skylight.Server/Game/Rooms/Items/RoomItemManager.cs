using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Skylight.API.Game.Furniture;
using Skylight.API.Game.Furniture.Floor;
using Skylight.API.Game.Furniture.Wall;
using Skylight.API.Game.Rooms.Items;
using Skylight.API.Game.Rooms.Items.Floor;
using Skylight.API.Game.Rooms.Items.Interactions;
using Skylight.API.Game.Rooms.Items.Wall;
using Skylight.API.Game.Rooms.Map;
using Skylight.API.Game.Users;
using Skylight.API.Numerics;
using Skylight.API.Registry;
using Skylight.Domain.Items;
using Skylight.Infrastructure;
using Skylight.Protocol.Packets.Data.Room.Engine;
using Skylight.Protocol.Packets.Data.Room.Object.Data.Wall;
using Skylight.Protocol.Packets.Outgoing.Room.Engine;
using Skylight.Server.Extensions;
using Skylight.Server.Game.Rooms.Private;

namespace Skylight.Server.Game.Rooms.Items;

internal sealed class RoomItemManager : IRoomItemManager
{
	private readonly PrivateRoom room;

	private readonly IRoomItemDomain normalRoomItemDomain;

	private readonly IDbContextFactory<SkylightContext> dbContextFactory;

	private readonly IUserManager userManager;

	private readonly IFurnitureManager furnitureManager;
	private readonly IFloorRoomItemStrategy floorRoomItemStrategy;
	private readonly IWallRoomItemStrategy wallRoomItemStrategy;

	private readonly IRoomItemInteractionManager itemInteractionManager;
	private readonly Dictionary<Type, IRoomItemInteractionHandler> interactionHandlers;

	private readonly Dictionary<RoomItemId, IFloorRoomItem> floorItems;
	private readonly Dictionary<RoomItemId, IWallRoomItem> wallItems;

	private readonly HashSet<IFloorRoomItem> floorItemsDatabaseQueue;
	private readonly HashSet<IWallRoomItem> wallItemsDatabaseQueue;

	private DynamicRoomItemsHandler buildersClubItemsHandler;
	private DynamicRoomItemsHandler transientItemsHandler;

	internal RoomItemManager(PrivateRoom room, IRoomLayout layout, IRegistryHolder registryHolder, IDbContextFactory<SkylightContext> dbContextFactory, IUserManager userManager, IFurnitureManager furnitureManager, IFloorRoomItemStrategy floorRoomItemStrategy, IWallRoomItemStrategy wallRoomItemStrategy, IRoomItemInteractionManager interactionManager)
	{
		this.room = room;

		this.normalRoomItemDomain = RoomItemDomains.Normal.Get(registryHolder);

		this.dbContextFactory = dbContextFactory;

		this.userManager = userManager;

		this.furnitureManager = furnitureManager;
		this.floorRoomItemStrategy = floorRoomItemStrategy;
		this.wallRoomItemStrategy = wallRoomItemStrategy;

		this.itemInteractionManager = interactionManager;
		this.interactionHandlers = this.itemInteractionManager.CreateHandlers(this.room);

		this.floorItems = [];
		this.wallItems = [];

		this.floorItemsDatabaseQueue = [];
		this.wallItemsDatabaseQueue = [];

		this.buildersClubItemsHandler = new DynamicRoomItemsHandler(RoomItemDomains.BuildersClub.Get(registryHolder));
		this.transientItemsHandler = new DynamicRoomItemsHandler(RoomItemDomains.Transient.Get(registryHolder));
	}

	public IEnumerable<IFloorRoomItem> FloorItems => this.floorItems.Values;
	public IEnumerable<IWallRoomItem> WallItems => this.wallItems.Values;

	public async Task LoadAsync(CancellationToken cancellationToken)
	{
		IFurnitureSnapshot furnitures = await this.furnitureManager.GetAsync().ConfigureAwait(false);

		await using SkylightContext dbContext = await this.dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

		HashSet<int>? updateUsers = null;
		await foreach (FloorItemEntity floorItem in dbContext.FloorItems
						   .AsNoTracking()
						   .Where(i => i.RoomId == this.room.Info.Id)
						   .Include(i => i.Data)
						   .AsAsyncEnumerable()
						   .WithCancellation(cancellationToken)
						   .ConfigureAwait(false))
		{
			if (floorItem.X == -1)
			{
				updateUsers ??= [];
				updateUsers.Add(floorItem.UserId);

				continue;
			}

			if (!furnitures.TryGetFloorFurniture(floorItem.FurnitureId, out IFloorFurniture? furniture))
			{
				throw new Exception($"Floor furniture {floorItem.FurnitureId} not found");
			}

			IUserInfo owner = await this.userManager.GetUserInfoAsync(floorItem.UserId, cancellationToken).ConfigureAwait(false) ?? throw new Exception($"User {floorItem.UserId} not found");

			Point3D position = new(floorItem.X, floorItem.Y, floorItem.Z);

			this.AddItemInternal(this.floorRoomItemStrategy.CreateFloorItem(new RoomItemId(this.normalRoomItemDomain, floorItem.Id), this.room, owner, furniture, position, floorItem.Direction, floorItem.Data?.ExtraData));
		}

		if (updateUsers is { Count: > 0 })
		{
			await dbContext.FloorItems.Where(f => f.RoomId == this.room.Info.Id && f.X == -1)
				.ExecuteUpdateAsync(setters =>
					setters.SetProperty(f => f.RoomId, (int?)null), cancellationToken)
				.ConfigureAwait(false);

			updateUsers.Clear();
		}

		await foreach (WallItemEntity wallItem in dbContext.WallItems
						  .AsNoTracking()
						  .Where(i => i.RoomId == this.room.Info.Id)
						  .AsAsyncEnumerable()
						  .WithCancellation(cancellationToken)
						  .ConfigureAwait(false))
		{
			if (wallItem.LocationX == -1)
			{
				updateUsers ??= [];
				updateUsers.Add(wallItem.UserId);

				continue;
			}

			if (!furnitures.TryGetWallFurniture(wallItem.FurnitureId, out IWallFurniture? furniture))
			{
				throw new Exception($"Wall furniture {wallItem.FurnitureId} not found");
			}

			IUserInfo owner = await this.userManager.GetUserInfoAsync(wallItem.UserId, cancellationToken).ConfigureAwait(false) ?? throw new Exception($"User {wallItem.UserId} not found");

			Point2D location = new(wallItem.LocationX, wallItem.LocationY);
			Point2D position = new(wallItem.PositionX, wallItem.PositionY);

			this.AddItemInternal(this.wallRoomItemStrategy.CreateWallItem(new RoomItemId(this.normalRoomItemDomain, wallItem.Id), this.room, owner, furniture, location, position, wallItem.Data?.ExtraData));
		}

		if (updateUsers is { Count: > 0 })
		{
			await dbContext.WallItems.Where(f => f.RoomId == this.room.Info.Id && f.LocationX == -1)
				.ExecuteUpdateAsync(setters =>
					setters.SetProperty(f => f.RoomId, (int?)null), cancellationToken)
				.ConfigureAwait(false);
		}
	}

	public void AddItem(IFloorRoomItem floorItem)
	{
		this.AddItemInternal(floorItem);

		if (floorItem.Id.Domain == this.normalRoomItemDomain)
		{
			this.floorItemsDatabaseQueue.Add(floorItem);
		}

		this.room.SendAsync(new ObjectAddOutgoingPacket<RoomItemId>(new ObjectData<RoomItemId>(floorItem.Id, floorItem.Furniture.Id, floorItem.Position.X, floorItem.Position.Y, floorItem.Position.Z, 0, 0, 0, floorItem.GetItemData()), floorItem.Owner.Username));
	}

	private void AddItemInternal(IFloorRoomItem item)
	{
		this.floorItems.Add(item.Id, item);

		this.AddItemToTile(item);

		item.OnPlace();
	}

	public void AddItem(IWallRoomItem wallItem)
	{
		this.AddItemInternal(wallItem);

		if (wallItem.Id.Domain == this.normalRoomItemDomain)
		{
			this.wallItemsDatabaseQueue.Add(wallItem);
		}

		this.room.SendAsync(new ItemAddOutgoingPacket<RoomItemId>(new ItemData<RoomItemId>(wallItem.Id, wallItem.Furniture.Id, new WallPosition(wallItem.Location.X, wallItem.Location.Y, wallItem.Position.X, wallItem.Position.Y), wallItem.GetItemData()), wallItem.Owner.Username));
	}

	private void AddItemInternal(IWallRoomItem item)
	{
		this.wallItems.Add(item.Id, item);

		this.AddItemToTile(item);

		item.OnPlace();
	}

	public IFloorRoomItem CreateItem(IRoomItemDomain domain, Func<RoomItemId, IFloorRoomItem> action)
	{
		RoomItemId id;
		if (domain == this.buildersClubItemsHandler.Domain)
		{
			id = this.buildersClubItemsHandler.GetNextFloorItemId();
		}
		else if (domain == this.transientItemsHandler.Domain)
		{
			id = this.transientItemsHandler.GetNextFloorItemId();
		}
		else
		{
			throw new ArgumentException("Unsupported domain");
		}

		IFloorRoomItem item = action(id);

		this.AddItem(item);

		return item;
	}

	public IWallRoomItem CreateItem(IRoomItemDomain domain, Func<RoomItemId, IWallRoomItem> action)
	{
		RoomItemId id;
		if (domain == this.buildersClubItemsHandler.Domain)
		{
			id = this.buildersClubItemsHandler.GetNextWallItemId();
		}
		else if (domain == this.transientItemsHandler.Domain)
		{
			id = this.transientItemsHandler.GetNextWallItemId();
		}
		else
		{
			throw new ArgumentException("Unsupported domain");
		}

		IWallRoomItem item = action(id);

		this.AddItem(item);

		return item;
	}

	public bool CanPlaceItem(IFloorFurniture floorFurniture, Point3D position, int direction, IUser? source)
	{
		if (this.itemInteractionManager.TryGetHandler(floorFurniture, out Type? handlerType)
			&& this.interactionHandlers.TryGetValue(handlerType, out IRoomItemInteractionHandler? value)
			&& !value.CanPlaceItem(floorFurniture, position.XY))
		{
			return false;
		}

		return source?.Id == this.room.Info.Owner.Id && this.ValidItemLocation(floorFurniture, position.XY, direction);
	}

	public bool CanPlaceItem(IWallFurniture wallFurniture, Point2D location, Point2D position, int direction, IUser? source)
	{
		if (this.itemInteractionManager.TryGetHandler(wallFurniture, out Type? handlerType)
			&& this.interactionHandlers.TryGetValue(handlerType, out IRoomItemInteractionHandler? value)
			&& !value.CanPlaceItem(wallFurniture, location))
		{
			return false;
		}

		return source?.Id == this.room.Info.Owner.Id && this.ValidItemLocation(wallFurniture, location, position, direction);
	}

	public bool CanMoveItem(IFloorRoomItem floorItem, Point3D position, int direction, IUser? source = null)
	{
		return source?.Id == this.room.Info.Owner.Id && this.ValidItemLocation(floorItem.Furniture, position.XY, direction);
	}

	public bool CanMoveItem(IWallRoomItem wallItem, Point2D location, Point2D position, int direction, IUser? source = null)
	{
		return source?.Id == this.room.Info.Owner.Id && this.ValidItemLocation(wallItem.Furniture, location, position, direction);
	}

	public bool CanPickupItem(IFloorRoomItem floorItem, IUser? source = null) => source?.Id == this.room.Info.Owner.Id;
	public bool CanPickupItem(IWallRoomItem floorItem, IUser? source = null) => source?.Id == this.room.Info.Owner.Id;

	public bool ValidItemLocation(IFloorFurniture floorFurniture, Point2D location, int direction)
	{
		foreach (Point2D point in floorFurniture.GetEffectiveTiles(direction))
		{
			if (!this.room.Map.IsValidLocation(location + point))
			{
				return false;
			}

			IRoomTile tile = this.room.Map.GetTile(location + point);
			if (tile.IsHole || tile.HasRoomUnit)
			{
				return false;
			}
		}

		return true;
	}

	public bool ValidItemLocation(IWallFurniture wallFurniture, Point2D location, Point2D position, int direction)
	{
		return true;
	}

	public double GetPlacementHeight(IFloorFurniture furniture, Point2D location, int direction)
	{
		double z = 0;

		foreach (Point2D point in furniture.GetEffectiveTiles(direction))
		{
			IRoomTile tile = this.room.Map.GetTile(location + point);

			double tileZ = tile.Position.Z;
			if (tileZ > z)
			{
				z = tileZ;
			}
		}

		return z;
	}

	private void AddItemToTile(IFloorRoomItem item)
	{
		Point2D location = item.Position.XY;

		foreach (Point2D point in item.EffectiveTiles)
		{
			this.room.Map.GetTile(location + point).AddItem(item);
		}
	}

	private void AddItemToTile(IWallRoomItem item)
	{
	}

	public void MoveItem(IFloorRoomItem floorItem, Point2D location, int direction)
	{
		this.RemoveItemFromTile(floorItem);

		Point3D position = new(location, this.GetPlacementHeight(floorItem.Furniture, location, direction));

		this.MoveItemInternal(floorItem, position, direction);

		this.room.SendAsync(new ObjectUpdateOutgoingPacket<RoomItemId>(new ObjectData<RoomItemId>(floorItem.Id, floorItem.Furniture.Id, position.X, position.Y, position.Z, direction, 0, 0, floorItem.GetItemData())));
	}

	public void MoveItem(IFloorRoomItem floorItem, Point3D position, int direction)
	{
		this.RemoveItemFromTile(floorItem);
		this.MoveItemInternal(floorItem, position, direction);

		this.room.SendAsync(new ObjectUpdateOutgoingPacket<RoomItemId>(new ObjectData<RoomItemId>(floorItem.Id, floorItem.Furniture.Id, position.X, position.Y, position.Z, direction, 0, 0, floorItem.GetItemData())));
	}

	private void MoveItemInternal(IFloorRoomItem item, Point3D position, int direction)
	{
		item.OnMove(position, direction);

		this.AddItemToTile(item);

		this.floorItemsDatabaseQueue.Add(item);
	}

	public void UpdateItem(IFloorRoomItem floorItem)
	{
		this.floorItemsDatabaseQueue.Add(floorItem);

		this.room.SendAsync(new ObjectDataUpdateOutgoingPacket<RoomItemId>(floorItem.Id, floorItem.GetItemData()));
	}

	public void UpdateItem(IWallRoomItem wallItem)
	{
	}

	public void RemoveItem(IFloorRoomItem floorItem)
	{
		if (!this.floorItems.Remove(floorItem.Id))
		{
			return;
		}

		this.floorItemsDatabaseQueue.Remove(floorItem);

		this.RemoveItemFromTile(floorItem);

		floorItem.OnRemove();

		this.room.SendAsync(new ObjectRemoveOutgoingPacket<RoomItemId>(floorItem.Id, false, 0, 0));
	}

	public void RemoveItem(IWallRoomItem wallItem)
	{
		if (!this.wallItems.Remove(wallItem.Id))
		{
			return;
		}

		this.wallItemsDatabaseQueue.Remove(wallItem);

		this.RemoveItemFromTile(wallItem);

		wallItem.OnRemove();

		this.room.SendAsync(new ItemRemoveOutgoingPacket<RoomItemId>(wallItem.Id, 0));
	}

	private void RemoveItemFromTile(IFloorRoomItem item)
	{
		Point2D location = item.Position.XY;

		foreach (Point2D point in item.EffectiveTiles)
		{
			this.room.Map.GetTile(location + point).RemoveItem(item);
		}
	}

	private void RemoveItemFromTile(IWallRoomItem item)
	{
	}

	public void Tick()
	{
		if (this.floorItemsDatabaseQueue.Count > 0 || this.wallItemsDatabaseQueue.Count > 0)
		{
			using SkylightContext dbContext = this.dbContextFactory.CreateDbContext();

			List<FloorItemDataEntity> itemData = [];
			foreach (IFloorRoomItem floorRoomItem in this.floorItemsDatabaseQueue)
			{
				FloorItemEntity item = new()
				{
					Id = floorRoomItem.Id.Id,
					UserId = floorRoomItem.Owner.Id,
					RoomId = this.room.Info.Id
				};

				dbContext.Attach(item);

				item.X = floorRoomItem.Position.X;
				item.Y = floorRoomItem.Position.Y;
				item.Z = floorRoomItem.Position.Z;
				item.Direction = floorRoomItem.Direction;

				if (floorRoomItem is IFurnitureItemData furnitureData)
				{
					itemData.Add(new FloorItemDataEntity
					{
						FloorItemId = floorRoomItem.Id.Id,
						ExtraData = furnitureData.GetExtraData()
					});
				}
			}

			List<WallItemDataEntity> wallData = [];
			foreach (IWallRoomItem wallRoomItem in this.wallItemsDatabaseQueue)
			{
				WallItemEntity item = new()
				{
					Id = wallRoomItem.Id.Id,
					UserId = wallRoomItem.Owner.Id,
					RoomId = this.room.Info.Id
				};

				dbContext.Attach(item);

				item.LocationX = wallRoomItem.Location.X;
				item.LocationY = wallRoomItem.Location.Y;
				item.PositionX = wallRoomItem.Position.X;
				item.PositionY = wallRoomItem.Position.Y;

				if (wallRoomItem is IFurnitureItemData furnitureData)
				{
					wallData.Add(new WallItemDataEntity
					{
						WallItemId = wallRoomItem.Id.Id,
						ExtraData = furnitureData.GetExtraData()
					});
				}
			}

			dbContext.SaveChanges();

			dbContext.WallItemsData.UpsertRange(wallData).Run();
			dbContext.FloorItemsData.UpsertRange(itemData).Run();

			this.floorItemsDatabaseQueue.Clear();
			this.wallItemsDatabaseQueue.Clear();
		}
	}

	public bool TryGetFloorItem(RoomItemId itemId, [NotNullWhen(true)] out IFloorRoomItem? item) => this.floorItems.TryGetValue(itemId, out item);
	public bool TryGetWallItem(RoomItemId itemId, [NotNullWhen(true)] out IWallRoomItem? item) => this.wallItems.TryGetValue(itemId, out item);

	public bool TryGetInteractionHandler<T>([NotNullWhen(true)] out T? handler)
		where T : IRoomItemInteractionHandler
	{
		Unsafe.SkipInit(out handler);

		return this.interactionHandlers.TryGetValue(typeof(T), out Unsafe.As<T?, IRoomItemInteractionHandler?>(ref handler));
	}

	private struct DynamicRoomItemsHandler
	{
		internal IRoomItemDomain Domain { get; }

		// TODO: Reuse ids
		private int nextFloorItemId;
		private int nextWallItemId;

		internal DynamicRoomItemsHandler(IRoomItemDomain domain)
		{
			this.Domain = domain;
		}

		internal RoomItemId GetNextFloorItemId() => new(this.Domain, ++this.nextFloorItemId);
		internal RoomItemId GetNextWallItemId() => new(this.Domain, ++this.nextWallItemId);
	}
}
