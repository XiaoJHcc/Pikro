use crate::frame::pv_frame;
use crate::status::{PvFailure, PvResult};

/// An embedded preview extracted without reading the sensor data. `data`,
/// `len` and `capacity` own a Rust `Vec<u8>` and are released once with
/// `pv_sparse_preview_free`. `flags` is reserved and always 0.
#[repr(C)]
#[derive(Debug)]
pub struct pv_sparse_preview {
    pub data: *mut u8,
    pub len: u64,
    pub capacity: u64,
    pub preview_width: u32,
    pub preview_height: u32,
    pub source_width: u32,
    pub source_height: u32,
    pub exif_orientation: u32,
    pub flags: u32,
    pub bytes_read: u64,
}

impl pv_sparse_preview {
    pub const fn empty() -> Self {
        Self {
            data: std::ptr::null_mut(),
            len: 0,
            capacity: 0,
            preview_width: 0,
            preview_height: 0,
            source_width: 0,
            source_height: 0,
            exif_orientation: 0,
            flags: 0,
            bytes_read: 0,
        }
    }
}

/// A single rendered frame with its effective full-resolution size and the
/// orientation code of the frame pixels (always 1: `render_output` already
/// applies orientation once).
#[repr(C)]
#[derive(Debug)]
pub struct pv_raw_frame_result {
    pub frame: pv_frame,
    pub source_width: u32,
    pub source_height: u32,
    pub exif_orientation: u32,
    pub output_spec: i32,
}

impl pv_raw_frame_result {
    pub const fn empty() -> Self {
        Self {
            frame: pv_frame::empty(),
            source_width: 0,
            source_height: 0,
            exif_orientation: 0,
            output_spec: 0,
        }
    }
}

#[cfg(target_pointer_width = "64")]
const _: () = {
    use std::mem::{offset_of, size_of};

    assert!(size_of::<pv_sparse_preview>() == 56);
    assert!(offset_of!(pv_sparse_preview, data) == 0);
    assert!(offset_of!(pv_sparse_preview, len) == 8);
    assert!(offset_of!(pv_sparse_preview, capacity) == 16);
    assert!(offset_of!(pv_sparse_preview, preview_width) == 24);
    assert!(offset_of!(pv_sparse_preview, preview_height) == 28);
    assert!(offset_of!(pv_sparse_preview, source_width) == 32);
    assert!(offset_of!(pv_sparse_preview, source_height) == 36);
    assert!(offset_of!(pv_sparse_preview, exif_orientation) == 40);
    assert!(offset_of!(pv_sparse_preview, flags) == 44);
    assert!(offset_of!(pv_sparse_preview, bytes_read) == 48);

    assert!(size_of::<pv_raw_frame_result>() == 64);
    assert!(offset_of!(pv_raw_frame_result, frame) == 0);
    assert!(offset_of!(pv_raw_frame_result, source_width) == 48);
    assert!(offset_of!(pv_raw_frame_result, source_height) == 52);
    assert!(offset_of!(pv_raw_frame_result, exif_orientation) == 56);
    assert!(offset_of!(pv_raw_frame_result, output_spec) == 60);
};

/// RAWmakase's flip bit code to EXIF orientation 1..=8, and vice versa.
pub fn exif_orientation_from_flip(flip: i32) -> u32 {
    match flip {
        0 => 1,
        1 => 2,
        2 => 4,
        3 => 3,
        4 => 5,
        5 => 8,
        6 => 6,
        7 => 7,
        _ => 1,
    }
}

/// Width and height from the first JPEG start-of-frame segment. Mirrors the
/// marker scan RAWmakase uses internally; `rawmakase-raw` does not export its
/// `jpeg_size` helper.
pub fn jpeg_dimensions(jpeg: &[u8]) -> Option<[u32; 2]> {
    let mut i = 2;
    while let [0xff, marker, ..] = *jpeg.get(i..)? {
        match marker {
            0xff => i += 1,
            0xc0..=0xcf if !matches!(marker, 0xc4 | 0xc8 | 0xcc) => {
                let frame = jpeg.get(i + 4..i + 9)?;
                let height = u16::from_be_bytes([frame[1], frame[2]]);
                let width = u16::from_be_bytes([frame[3], frame[4]]);
                return (width > 0 && height > 0).then_some([u32::from(width), u32::from(height)]);
            }
            0xda | 0xd9 => return None,
            0x01 | 0xd0..=0xd7 => i += 2,
            _ => {
                let length = jpeg.get(i + 2..i + 4)?;
                i += 2 + usize::from(u16::from_be_bytes([length[0], length[1]]));
            }
        }
    }
    None
}

pub unsafe fn free_sparse_preview(out: *mut pv_sparse_preview) -> PvResult<()> {
    if out.is_null() {
        return Err(PvFailure::invalid_argument(
            "sparse preview pointer is null",
        ));
    }
    let preview = unsafe { out.read() };
    if preview.data.is_null() {
        return Err(PvFailure::invalid_argument(
            "sparse preview data is null or preview was already freed",
        ));
    }
    if preview.len > preview.capacity {
        return Err(PvFailure::invalid_argument(
            "sparse preview len exceeds capacity",
        ));
    }
    let len = usize::try_from(preview.len)
        .map_err(|_| PvFailure::invalid_argument("sparse preview len does not fit usize"))?;
    let capacity = usize::try_from(preview.capacity)
        .map_err(|_| PvFailure::invalid_argument("sparse preview capacity does not fit usize"))?;
    if capacity > isize::MAX as usize {
        return Err(PvFailure::invalid_argument(
            "sparse preview capacity overflows isize::MAX",
        ));
    }
    drop(unsafe { Vec::from_raw_parts(preview.data, len, capacity) });
    unsafe { out.write(pv_sparse_preview::empty()) };
    Ok(())
}
