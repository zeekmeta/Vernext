//! 在成熟解析器物化元数据前预检结构预算；只负责长度与数量，不替代解压、路径和 CRC 校验。
//! 顺序预读已验证的同一句柄后复位，复用 tar 的头与 PAX 文法，避免两次读取的物理位置不同。

use anyhow::{Context, Result, ensure};
use flate2::read::GzDecoder;
use std::fs::File;
use std::io::{Read, Seek, SeekFrom};

use crate::protocol::{ArchiveFormat, Package};

const METADATA_BLOCK: u64 = 1024 * 1024;
const METADATA_TOTAL: u64 = 16 * 1024 * 1024;

pub(crate) fn validate(input: &mut File, package: &Package) -> Result<()> {
    match package.format {
        ArchiveFormat::Zip => zip(input, package.max_entries)?,
        ArchiveFormat::TarGz => tar(&mut GzDecoder::new(&mut *input), package)?,
    }
    input.rewind()?;
    Ok(())
}

fn tar(input: &mut impl Read, package: &Package) -> Result<()> {
    let mut header = [0; 512];
    let mut buffer = [0; 64 * 1024];
    let (mut metadata, mut content, mut records) = (0, 0, 0);
    let mut local_size = None;
    loop {
        input.read_exact(&mut header)?;
        if header.iter().all(|b| *b == 0) {
            let mut tail = Vec::new();
            input.take(64 * 1024 + 1).read_to_end(&mut tail)?;
            ensure!(
                tail.len() <= 64 * 1024 && tail.iter().all(|b| *b == 0),
                "Invalid tar padding."
            );
            return Ok(());
        }
        records += 1;
        ensure!(
            records <= package.max_entries * 4 + 2,
            "Archive contains too many structural records."
        );
        let header = tar::Header::from_byte_slice(&header);
        let mut length = header.entry_size()?;
        let kind = header.entry_type().as_byte();
        if matches!(kind, b'x' | b'g' | b'L' | b'K') {
            // tar 只将 USTAR/GNU 的局部 PAX 和长名称头折叠到下一条目；全局 PAX 会被解压层拒绝。
            ensure!(
                kind != b'g' && (header.as_ustar().is_some() || header.as_gnu().is_some()),
                "Unsupported tar extension header."
            );
            ensure!(
                length <= METADATA_BLOCK && length <= METADATA_TOTAL - metadata,
                "Archive metadata exceeds its size limit."
            );
            metadata += length;
            let mut bytes = vec![0; length as usize];
            input.read_exact(&mut bytes)?;
            if kind == b'x' {
                local_size = pax_size(&bytes)?;
            }
        } else {
            ensure!(
                matches!(
                    header.entry_type(),
                    tar::EntryType::Regular | tar::EntryType::Directory | tar::EntryType::Symlink
                ),
                "Hard links and special archive entries are not supported."
            );
            length = local_size.unwrap_or(length);
            local_size = None;
            ensure!(
                length <= package.max_expanded_bytes - content,
                "Archive exceeds the expanded size limit."
            );
            content += length;
            skip(input, length, &mut buffer)?;
        }
        skip(input, (512 - length % 512) % 512, &mut buffer)?;
    }
}

fn pax_size(bytes: &[u8]) -> Result<Option<u64>> {
    let mut size = None;
    // 使用后续解压器相同的记录划分；无效记录直接拒绝，不能跳过后继续应用 size。
    for extension in tar::PaxExtensions::new(bytes) {
        let extension = extension.context("Invalid PAX record")?;
        if extension.key_bytes() == b"size" {
            ensure!(size.is_none(), "Duplicate PAX size.");
            size = Some(
                extension
                    .value()?
                    .parse::<u64>()
                    .context("Invalid PAX size")?,
            );
        }
    }
    Ok(size)
}

fn skip(input: &mut impl Read, mut count: u64, buffer: &mut [u8]) -> Result<()> {
    while count > 0 {
        let size = count.min(buffer.len() as u64) as usize;
        input.read_exact(&mut buffer[..size])?;
        count -= size as u64;
    }
    Ok(())
}

fn u16_le(bytes: &[u8]) -> u64 {
    u64::from(u16::from_le_bytes(bytes[..2].try_into().unwrap()))
}
fn u32_le(bytes: &[u8]) -> u64 {
    u64::from(u32::from_le_bytes(bytes[..4].try_into().unwrap()))
}
fn u64_le(bytes: &[u8]) -> u64 {
    u64::from_le_bytes(bytes[..8].try_into().unwrap())
}

fn zip(input: &mut File, max_entries: u64) -> Result<()> {
    let length = input.metadata()?.len();
    let mut tail = vec![0; length.min(65557) as usize];
    input.seek(SeekFrom::Start(length - tail.len() as u64))?;
    input.read_exact(&mut tail)?;
    ensure!(tail.len() >= 22, "Invalid ZIP end record.");
    let end = (0..=tail.len() - 22)
        .rev()
        .find(|i| u32_le(&tail[*i..]) == 0x06054b50)
        .context("Invalid ZIP end record")?;
    ensure!(
        end + 22 + u16_le(&tail[end + 20..]) as usize == tail.len(),
        "Ambiguous ZIP end record."
    );
    let mut entries = u16_le(&tail[end + 10..]);
    let mut bytes = u32_le(&tail[end + 12..]);
    let mut offset = u32_le(&tail[end + 16..]);
    let mut directory_end = length - tail.len() as u64 + end as u64;
    let mut metadata = 0;
    ensure!(
        u16_le(&tail[end + 4..]) == 0
            && u16_le(&tail[end + 6..]) == 0
            && u16_le(&tail[end + 8..]) == entries,
        "Multi-disk ZIP archives are not supported."
    );
    if entries == u64::from(u16::MAX)
        || bytes == u64::from(u32::MAX)
        || offset == u64::from(u32::MAX)
    {
        let position = directory_end;
        ensure!(position >= 20, "Invalid ZIP64 locator.");
        input.seek(SeekFrom::Start(position - 20))?;
        let mut locator = [0; 20];
        input.read_exact(&mut locator)?;
        ensure!(u32_le(&locator) == 0x07064b50, "Missing ZIP64 locator.");
        ensure!(
            u32_le(&locator[4..]) == 0 && u32_le(&locator[16..]) == 1,
            "Multi-disk ZIP archives are not supported."
        );
        let zip64 = u64_le(&locator[8..]);
        ensure!(
            zip64 <= position - 20 && position - 20 - zip64 >= 56,
            "Invalid ZIP64 position."
        );
        input.seek(SeekFrom::Start(zip64))?;
        let mut record = [0; 56];
        input.read_exact(&mut record)?;
        ensure!(u32_le(&record) == 0x06064b50, "Invalid ZIP64 end record.");
        let record_size = u64_le(&record[4..]);
        ensure!(
            record_size >= 44 && record_size == position - 20 - zip64 - 12,
            "Invalid ZIP64 record size or boundary."
        );
        // record_size 不含签名和长度字段；固定内容为 44 字节，其余会被 zip 库一次性分配。
        metadata = record_size - 44;
        directory_end = zip64;
        entries = u64_le(&record[32..]);
        bytes = u64_le(&record[40..]);
        offset = u64_le(&record[48..]);
        ensure!(
            u32_le(&record[16..]) == 0
                && u32_le(&record[20..]) == 0
                && u64_le(&record[24..]) == entries,
            "Multi-disk ZIP archives are not supported."
        );
    }
    ensure!(
        entries <= max_entries
            && metadata <= METADATA_TOTAL
            && bytes <= METADATA_TOTAL - metadata
            && offset <= directory_end
            && bytes <= directory_end - offset,
        "ZIP directory exceeds its resource limit."
    );
    input.seek(SeekFrom::Start(offset))?;
    let mut consumed = 0;
    let mut entry = [0; 46];
    for _ in 0..entries {
        ensure!(bytes - consumed >= 46, "Incomplete ZIP directory.");
        input.read_exact(&mut entry)?;
        ensure!(u32_le(&entry) == 0x02014b50, "Invalid ZIP directory entry.");
        let extra = u16_le(&entry[28..]) + u16_le(&entry[30..]) + u16_le(&entry[32..]);
        consumed += 46;
        ensure!(extra <= bytes - consumed, "ZIP directory length mismatch.");
        input.seek(SeekFrom::Current(extra as i64))?;
        consumed += extra;
    }
    ensure!(consumed == bytes, "ZIP directory length mismatch.");
    Ok(())
}
