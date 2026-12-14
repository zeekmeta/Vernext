// 管理台共用的日期、大小展示和列表文本分隔，不承担服务端校验规则。
const dateFormatter = new Intl.DateTimeFormat('zh-CN', { dateStyle: 'medium', timeStyle: 'short' });
export const date = (value: string) => dateFormatter.format(new Date(value));
export const size = (bytes: number) => bytes >= 1024 * 1024 ? (bytes / 1024 / 1024).toFixed(1) + ' MB' : Math.ceil(bytes / 1024) + ' KB';
export const splitList = (text: string) => text.split(/[\s,，]+/).map(value => value.trim()).filter(Boolean);
