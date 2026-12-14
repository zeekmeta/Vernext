// 优先保留仍有效的选择，默认与 SDK 一致。
export function resolveChannel(channels: readonly string[], selected: string) {
  if (channels.includes(selected)) return selected;
  return channels.includes('stable') ? 'stable' : channels[0] ?? '';
}
