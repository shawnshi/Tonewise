use crate::{
    DjEnergy, DjVocals, classify_lyrics_text, dedup_strings_ci, is_classical_track,
    looks_like_itunnorm, normalize_album_artist, normalize_dj_scenes, normalize_genre,
    normalize_year, parse_gain_db, parse_itunnorm_db, parse_movement_number, parse_r128_gain_db,
    split_artists_preserving_whitelist, split_composers_preserving_whitelist, split_multi_value,
    split_work_and_movement,
};
use lofty::file::FileType;
use lofty::tag::{Accessor, ItemKey, Tag};

#[derive(Debug, Clone, Default)]
pub struct ExtractedTagMetadata {
    pub title: Option<String>,
    pub album: Option<String>,
    pub album_artist: Option<String>,
    pub artists: Vec<String>,
    pub composers: Vec<String>,
    pub conductors: Vec<String>,
    pub genre: Option<String>,
    pub work_name: Option<String>,
    pub movement_name: Option<String>,
    pub movement_number: Option<u32>,
    pub disc_number: u32,
    pub track_number: u32,
    pub publisher: Option<String>,
    pub year: Option<u16>,
    pub original_date: Option<String>,
    pub release_type: Option<String>,
    pub replaygain_track_db: Option<f32>,
    pub replaygain_album_db: Option<f32>,
    pub replaygain_peak: Option<f32>,
    pub dj_scene: Vec<String>,
    pub dj_vocals: Option<DjVocals>,
    pub dj_energy: Option<DjEnergy>,
    pub tempo_bpm: Option<f32>,
    pub moods: Vec<String>,
    pub lyrics_hint: Option<String>,
    pub isrc: Option<String>,
    pub musicbrainz_recording_id: Option<String>,
    pub musicbrainz_release_id: Option<String>,
    pub catalog_number: Option<String>,
}

pub fn canonical_codec_name(file_type: Option<FileType>, ext_lower: &str) -> String {
    match file_type {
        Some(FileType::Flac) => "flac".to_string(),
        Some(FileType::Mpeg) => "mp3".to_string(),
        Some(FileType::Vorbis) => "ogg".to_string(),
        Some(FileType::Opus) => "opus".to_string(),
        Some(FileType::Wav) => "wav".to_string(),
        Some(FileType::Aiff) => "aiff".to_string(),
        Some(FileType::Aac) => "aac".to_string(),
        Some(FileType::Ape) => "ape".to_string(),
        Some(FileType::WavPack) => "wv".to_string(),
        Some(FileType::Mp4) => {
            if matches!(ext_lower, "m4a" | "alac" | "aac") {
                ext_lower.to_string()
            } else {
                "mp4".to_string()
            }
        }
        Some(other) => {
            if !ext_lower.is_empty() {
                ext_lower.to_string()
            } else {
                format!("{other:?}").to_ascii_lowercase()
            }
        }
        None => ext_lower.to_string(),
    }
}

pub fn extract_lyrics_hint_from_tag(tag: &Tag) -> Option<String> {
    if let Some(lyr) = tag.get_string(&ItemKey::Lyrics)
        && let Some(hint) = classify_lyrics_text(lyr)
    {
        return Some(hint.to_string());
    }
    if let Some(lyricist) = tag.get_string(&ItemKey::Lyricist).map(str::trim)
        && !lyricist.is_empty()
        && !lyricist.eq_ignore_ascii_case("none")
        && !lyricist.eq_ignore_ascii_case("instrumental")
        && !lyricist.contains("纯音乐")
    {
        return Some("vocal".to_string());
    }
    for item in tag.items() {
        if let ItemKey::Unknown(k) = item.key() {
            let up = k.to_ascii_uppercase();
            if matches!(up.as_str(), "LYRICS" | "UNSYNCEDLYRICS" | "USLT" | "SYLT")
                && let Some(val) = item.value().text()
                && let Some(hint) = classify_lyrics_text(val)
            {
                return Some(hint.to_string());
            }
        }
    }
    None
}

pub fn extract_tags_from_tag(tag: &Tag) -> ExtractedTagMetadata {
    let mut out = ExtractedTagMetadata {
        title: tag
            .title()
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty()),
        album: tag
            .album()
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty()),
        disc_number: tag.disk().unwrap_or(0),
        track_number: tag.track().unwrap_or(0),
        publisher: tag
            .get_string(&ItemKey::Publisher)
            .or_else(|| tag.get_string(&ItemKey::Label))
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(str::to_string),
        year: tag.year().map(|y| y as u16),
        ..ExtractedTagMetadata::default()
    };

    let raw_genres: Vec<&str> = tag.get_strings(&ItemKey::Genre).collect();
    out.genre = if !raw_genres.is_empty() {
        let joined = raw_genres.join("; ");
        let norm = normalize_genre(&joined);
        if norm.is_empty() { None } else { Some(norm) }
    } else {
        tag.genre()
            .map(|s| normalize_genre(&s))
            .filter(|s| !s.is_empty())
    };

    out.album_artist = tag
        .get_string(&ItemKey::AlbumArtist)
        .or_else(|| {
            tag.items().find_map(|it| match it.key() {
                ItemKey::Unknown(k) if k.eq_ignore_ascii_case("ALBUM ARTIST") => it.value().text(),
                _ => None,
            })
        })
        .map(normalize_album_artist)
        .filter(|s| !s.is_empty());

    for item in tag.get_strings(&ItemKey::TrackArtists) {
        out.artists.extend(split_artists_preserving_whitelist(item));
    }
    if out.artists.is_empty()
        && let Some(a) = tag.artist()
    {
        out.artists = split_artists_preserving_whitelist(&a);
    }

    for item in tag.get_strings(&ItemKey::Composer) {
        out.composers
            .extend(split_composers_preserving_whitelist(item));
    }
    for item in tag.get_strings(&ItemKey::Conductor) {
        out.conductors
            .extend(split_artists_preserving_whitelist(item));
    }

    out.work_name = tag
        .get_string(&ItemKey::Work)
        .or_else(|| tag.get_string(&ItemKey::ContentGroup))
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_string);
    out.movement_name = tag
        .get_string(&ItemKey::Movement)
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_string);
    out.movement_number = tag
        .get_string(&ItemKey::MovementNumber)
        .and_then(parse_movement_number);

    out.original_date = tag
        .get_string(&ItemKey::OriginalReleaseDate)
        .or_else(|| tag.get_string(&ItemKey::RecordingDate))
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty());
    if out.year.is_none()
        && let Some(ref d) = out.original_date
    {
        out.year = normalize_year(d);
    }
    out.release_type = tag
        .get_string(&ItemKey::FlagCompilation)
        .filter(|v| v.trim() == "1")
        .map(|_| "compilation".to_string());

    out.replaygain_track_db = tag
        .get_string(&ItemKey::ReplayGainTrackGain)
        .and_then(parse_gain_db);
    out.replaygain_album_db = tag
        .get_string(&ItemKey::ReplayGainAlbumGain)
        .and_then(parse_gain_db);
    out.replaygain_peak = tag
        .get_string(&ItemKey::ReplayGainTrackPeak)
        .and_then(|s| s.trim().parse::<f32>().ok())
        .filter(|v| v.is_finite());

    out.tempo_bpm = tag
        .get_string(&ItemKey::Bpm)
        .or_else(|| tag.get_string(&ItemKey::IntegerBpm))
        .and_then(|s| s.trim().parse::<f32>().ok())
        .filter(|v| v.is_finite() && *v > 0.0);
    for m in tag.get_strings(&ItemKey::Mood) {
        out.moods.extend(split_multi_value(m));
    }

    if let Some(lyr) = tag.get_string(&ItemKey::Lyrics) {
        out.lyrics_hint = classify_lyrics_text(lyr).map(str::to_string);
    }
    if out.lyrics_hint.is_none()
        && let Some(lyricist) = tag.get_string(&ItemKey::Lyricist).map(str::trim)
        && !lyricist.is_empty()
        && !lyricist.eq_ignore_ascii_case("none")
        && !lyricist.eq_ignore_ascii_case("instrumental")
        && !lyricist.contains("纯音乐")
    {
        out.lyrics_hint = Some("vocal".to_string());
    }
    out.isrc = tag
        .get_string(&ItemKey::Isrc)
        .map(str::trim)
        .filter(|s| s.len() >= 10)
        .map(str::to_string);
    out.musicbrainz_recording_id = tag
        .get_string(&ItemKey::MusicBrainzRecordingId)
        .or_else(|| tag.get_string(&ItemKey::MusicBrainzTrackId))
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_string);
    out.musicbrainz_release_id = tag
        .get_string(&ItemKey::MusicBrainzReleaseId)
        .or_else(|| tag.get_string(&ItemKey::MusicBrainzReleaseGroupId))
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_string);
    out.catalog_number = tag
        .get_string(&ItemKey::CatalogNumber)
        .or_else(|| tag.get_string(&ItemKey::Barcode))
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_string);

    let mut r128_track_db: Option<f32> = None;
    let mut r128_album_db: Option<f32> = None;
    let mut itunnorm_db: Option<f32> = None;

    for item in tag.items() {
        let desc = match item.key() {
            ItemKey::Unknown(k) => k.to_ascii_uppercase(),
            ItemKey::Comment => {
                if itunnorm_db.is_none()
                    && let Some(val) = item.value().text()
                    && looks_like_itunnorm(val)
                {
                    itunnorm_db = parse_itunnorm_db(val);
                }
                continue;
            }
            _ => continue,
        };
        let Some(val) = item.value().text() else {
            continue;
        };
        match desc.as_str() {
            "R128_TRACK_GAIN" if r128_track_db.is_none() => {
                r128_track_db = parse_r128_gain_db(val);
            }
            "R128_ALBUM_GAIN" if r128_album_db.is_none() => {
                r128_album_db = parse_r128_gain_db(val);
            }
            "ITUNNORM" | "COMM:ITUNNORM" | "----:COM.APPLE.ITUNES:ITUNNORM"
                if itunnorm_db.is_none() =>
            {
                itunnorm_db = parse_itunnorm_db(val);
            }
            "DJ_SCENE" => out.dj_scene.extend(normalize_dj_scenes(val)),
            "DJ_VOCALS" if out.dj_vocals.is_none() => {
                out.dj_vocals = DjVocals::parse(val);
            }
            "DJ_ENERGY" if out.dj_energy.is_none() => {
                out.dj_energy = DjEnergy::parse(val);
            }
            "TEMPO" if out.tempo_bpm.is_none() => {
                if let Ok(b) = val.trim().parse::<f32>()
                    && b.is_finite()
                    && b > 0.0
                {
                    out.tempo_bpm = Some(b);
                }
            }
            "WORK" | "GROUPING" | "CONTENTGROUP" if out.work_name.is_none() => {
                let trimmed = val.trim();
                if !trimmed.is_empty() {
                    out.work_name = Some(trimmed.to_string());
                }
            }
            "MOVEMENT" | "MOVEMENTNAME" if out.movement_name.is_none() => {
                let trimmed = val.trim();
                if !trimmed.is_empty() {
                    out.movement_name = Some(trimmed.to_string());
                }
            }
            "MOVEMENTNUMBER" if out.movement_number.is_none() => {
                out.movement_number = parse_movement_number(val);
            }
            "COMPOSER" if out.composers.is_empty() => {
                out.composers
                    .extend(split_composers_preserving_whitelist(val));
            }
            "CONDUCTOR" if out.conductors.is_empty() => {
                out.conductors
                    .extend(split_artists_preserving_whitelist(val));
            }
            "REPLAYGAIN_ALBUM_GAIN" if out.replaygain_album_db.is_none() => {
                out.replaygain_album_db = parse_gain_db(val);
            }
            "REPLAYGAIN_TRACK_GAIN" if out.replaygain_track_db.is_none() => {
                out.replaygain_track_db = parse_gain_db(val);
            }
            "PUBLISHER" | "LABEL" | "ORGANIZATION" if out.publisher.is_none() => {
                let trimmed = val.trim();
                if !trimmed.is_empty() {
                    out.publisher = Some(trimmed.to_string());
                }
            }
            "LYRICS" | "UNSYNCEDLYRICS" | "USLT" | "SYLT" if out.lyrics_hint.is_none() => {
                out.lyrics_hint = classify_lyrics_text(val).map(str::to_string);
            }
            "ISRC" | "TSRC" if out.isrc.is_none() => {
                let trimmed = val.trim();
                if trimmed.len() >= 10 {
                    out.isrc = Some(trimmed.to_string());
                }
            }
            "MUSICBRAINZ_TRACKID"
            | "MUSICBRAINZ TRACK ID"
            | "MUSICBRAINZ_RELEASETRACKID"
                if out.musicbrainz_recording_id.is_none() =>
            {
                let trimmed = val.trim();
                if !trimmed.is_empty() {
                    out.musicbrainz_recording_id = Some(trimmed.to_string());
                }
            }
            "MUSICBRAINZ_ALBUMID" | "MUSICBRAINZ ALBUM ID"
                if out.musicbrainz_release_id.is_none() =>
            {
                let trimmed = val.trim();
                if !trimmed.is_empty() {
                    out.musicbrainz_release_id = Some(trimmed.to_string());
                }
            }
            "CATALOGNUMBER" | "CATALOG" | "BARCODE" if out.catalog_number.is_none() => {
                let trimmed = val.trim();
                if !trimmed.is_empty() {
                    out.catalog_number = Some(trimmed.to_string());
                }
            }
            _ => {}
        }
    }

    // Precedence: R128_*_GAIN (Opus/Vorbis standard) -> ReplayGain 2.0 -> iTunNORM fallback
    if r128_track_db.is_some() {
        out.replaygain_track_db = r128_track_db;
    } else if out.replaygain_track_db.is_none() {
        out.replaygain_track_db = itunnorm_db;
    }
    if r128_album_db.is_some() {
        out.replaygain_album_db = r128_album_db;
    }

    out
}

pub fn apply_classical_work_movement_fallback(
    title: &str,
    genre: Option<&str>,
    composers: &[String],
    conductors: &[String],
    work_name: &mut Option<String>,
    movement_name: &mut Option<String>,
    movement_number: &mut Option<u32>,
) {
    let genre_str = genre.unwrap_or("");
    let primary_composer = composers.first().map(String::as_str);
    let primary_conductor = conductors.first().map(String::as_str);
    if (!title.is_empty() || work_name.is_some() || movement_name.is_some())
        && is_classical_track(
            genre_str,
            work_name.as_deref(),
            primary_composer,
            primary_conductor,
            title,
        )
        && (work_name.is_none() || movement_name.is_none() || movement_number.is_none())
    {
        let parsed = split_work_and_movement(
            title,
            work_name.as_deref(),
            movement_name.as_deref(),
            *movement_number,
        );
        if work_name.is_none() && !parsed.work.is_empty() {
            *work_name = Some(parsed.work);
        }
        if movement_name.is_none() && !parsed.movement.is_empty() {
            *movement_name = Some(parsed.movement);
        }
        if movement_number.is_none() {
            *movement_number = parsed.movement_number;
        }
    }
}

pub fn dedup_metadata_lists(meta: &mut ExtractedTagMetadata) {
    dedup_strings_ci(&mut meta.artists);
    dedup_strings_ci(&mut meta.composers);
    dedup_strings_ci(&mut meta.conductors);
    dedup_strings_ci(&mut meta.dj_scene);
    dedup_strings_ci(&mut meta.moods);
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn canonical_codec_name_maps_containers_and_extensions() {
        assert_eq!(canonical_codec_name(Some(FileType::Flac), "flac"), "flac");
        assert_eq!(canonical_codec_name(Some(FileType::Mpeg), "mp3"), "mp3");
        assert_eq!(canonical_codec_name(Some(FileType::Mp4), "m4a"), "m4a");
        assert_eq!(canonical_codec_name(Some(FileType::Mp4), "alac"), "alac");
        assert_eq!(canonical_codec_name(Some(FileType::Mp4), "mp4"), "mp4");
        assert_eq!(canonical_codec_name(None, "dsf"), "dsf");
    }

    #[test]
    fn parses_r128_and_itunnorm_gain_values() {
        // R128 Q7.8: 0 -> +5.0 dB (shifted from -23 to -18 LUFS), -1280 (-5 dB) -> 0.0 dB
        assert_eq!(parse_r128_gain_db("0"), Some(5.0));
        assert_eq!(parse_r128_gain_db("-1280"), Some(0.0));
        assert!((parse_r128_gain_db("-2048").unwrap() - (-3.0)).abs() < 1e-4);

        // iTunNORM: 000003E8 (1000 decimal) -> 0.0 dB; 00000FA0 (4000 decimal) -> -6.02 dB
        let norm_0 = " 000003E8 000003E8 000009C4 000009C4 00024CA8 00024CA8 00007FFF 00007FFF 00024CA8 00024CA8";
        assert!(looks_like_itunnorm(norm_0));
        assert!((parse_itunnorm_db(norm_0).unwrap() - 0.0).abs() < 1e-3);
        let norm_hot = "00000FA0 00000FA0 000009C4 000009C4 00000000 00000000 00007FFF 00007FFF 00000000 00000000";
        assert!((parse_itunnorm_db(norm_hot).unwrap() - (-6.0206)).abs() < 1e-2);
        let norm_fallback = "00000000 00000000 00001388 00001388 00000000 00000000 00007FFF 00007FFF 00000000 00000000";
        assert!((parse_itunnorm_db(norm_fallback).unwrap() - (-3.0103)).abs() < 1e-2);
        assert!(!looks_like_itunnorm("not a soundcheck tag"));
    }
}
