// SPDX-License-Identifier: AGPL-3.0-only
namespace CharacterTransfer;

public sealed record TransferSkill(long Type, int Level, long Points);
public sealed record TransferAsset(long Id, long Type, long Location, string Flag, long Quantity, bool Singleton, string? Name);
public sealed record TransferAttributes(double Charisma, double Intelligence, double Memory, double Perception, double Willpower);
public sealed record TransferPilot(int Version, string Origin, long OriginalPilot, string Name, long Bloodline, long Race,
    int Gender, long Corporation, long Station, long Ship, long ShipType, long WalletCents, long FreePoints,
    TransferAttributes Attributes, TransferSkill[] Skills, TransferAsset[] Assets, long[] Implants);
