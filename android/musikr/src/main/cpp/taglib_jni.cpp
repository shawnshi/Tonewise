/*
 * Copyright (c) 2024 Auxio Project
 * taglib_jni.cpp is part of Auxio.
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */
 
#include <jni.h>
#include <algorithm>
#include <array>
#include <cerrno>
#include <cstring>
#include <string>
#include <sys/stat.h>
#include <unistd.h>
#include "JniCache.h"
#include "JInputStream.h"
#include "JClassRef.h"
#include "JStringRef.h"
#include "JMetadataBuilder.h"
#include "JObjectRef.h"
#include "util.h"

#include "taglib/aifffile.h"
#include "taglib/dsdiffdiintag.h"
#include "taglib/dsdifffile.h"
#include "taglib/dsffile.h"
#include "taglib/fileref.h"
#include "taglib/flacfile.h"
#include "taglib/infotag.h"
#include "taglib/mp4file.h"
#include "taglib/mp4properties.h"
#include "taglib/mpegfile.h"
#include "taglib/oggflacfile.h"
#include "taglib/opusfile.h"
#include "taglib/vorbisfile.h"
#include "taglib/wavfile.h"

bool parseMpeg(const std::string &name, TagLib::MPEG::File *mpegFile,
        JMetadataBuilder &jBuilder) {
    auto id3v1Tag = mpegFile->ID3v1Tag();
    if (id3v1Tag != nullptr) {
        try {
            jBuilder.setId3v1(*id3v1Tag);
        } catch (std::exception &e) {
            LOGE("Unable to parse ID3v1 tag in %s: %s", name.c_str(), e.what());
        }
    }
    auto id3v2Tag = mpegFile->ID3v2Tag();
    if (id3v2Tag != nullptr) {
        try {
            jBuilder.setId3v2(*id3v2Tag);
        } catch (std::exception &e) {
            LOGE("Unable to parse ID3v2 tag in %s: %s", name.c_str(), e.what());
        }
    }
    return true;
}

bool parseMp4(const std::string &name, TagLib::MP4::File *mp4File,
        JMetadataBuilder &jBuilder) {
    auto tag = mp4File->tag();
    if (tag != nullptr) {
        try {
            jBuilder.setMp4(*tag);
        } catch (std::exception &e) {
            LOGE("Unable to parse MP4 tag in %s: %s", name.c_str(), e.what());
        }
    }
    return true;
}

bool parseFlac(const std::string &name, TagLib::FLAC::File *flacFile,
        JMetadataBuilder &jBuilder) {
    auto id3v1Tag = flacFile->ID3v1Tag();
    if (id3v1Tag != nullptr) {
        try {
            jBuilder.setId3v1(*id3v1Tag);
        } catch (std::exception &e) {
            LOGE("Unable to parse ID3v1 tag in %s: %s", name.c_str(), e.what());
        }
    }
    auto id3v2Tag = flacFile->ID3v2Tag();
    if (id3v2Tag != nullptr) {
        try {
            jBuilder.setId3v2(*id3v2Tag);
        } catch (std::exception &e) {
            LOGE("Unable to parse ID3v2 tag in %s: %s", name.c_str(), e.what());
        }
    }
    auto xiphComment = flacFile->xiphComment();
    if (xiphComment != nullptr) {
        try {
            jBuilder.setXiph(*xiphComment);
        } catch (std::exception &e) {
            LOGE("Unable to parse Xiph comment in %s: %s", name.c_str(),
                    e.what());
        }
    }
    auto pics = flacFile->pictureList();
    jBuilder.setFlacPictures(pics);
    return true;
}

bool parseOpus(const std::string &name, TagLib::Ogg::Opus::File *opusFile,
        JMetadataBuilder &jBuilder) {
    auto tag = opusFile->tag();
    if (tag != nullptr) {
        try {
            jBuilder.setXiph(*tag);
        } catch (std::exception &e) {
            LOGE("Unable to parse Xiph comment in %s: %s", name.c_str(),
                    e.what());
        }
    }
    return true;
}

bool parseVorbis(const std::string &name, TagLib::Ogg::Vorbis::File *vorbisFile,
        JMetadataBuilder &jBuilder) {
    auto tag = vorbisFile->tag();
    if (tag != nullptr) {
        try {
            jBuilder.setXiph(*tag);
        } catch (std::exception &e) {
            LOGE("Unable to parse Xiph comment %s: %s", name.c_str(), e.what());
        }
    }
    return true;
}

bool parseWav(const std::string &name, TagLib::RIFF::WAV::File *wavFile,
        JMetadataBuilder &jBuilder) {
    if (wavFile->hasInfoTag()) {
        if (auto infoTag = wavFile->InfoTag()) {
            try {
                jBuilder.setGenericTag(*infoTag);
            } catch (std::exception &e) {
                LOGE("Unable to parse RIFF INFO tag in %s: %s", name.c_str(), e.what());
            }
        }
    }
    if (wavFile->hasID3v2Tag()) {
        if (auto tag = wavFile->ID3v2Tag()) {
            try {
                jBuilder.setId3v2(*tag);
            } catch (std::exception &e) {
                LOGE("Unable to parse ID3v2 tag in %s: %s", name.c_str(), e.what());
            }
        }
    }
    return true;
}

bool parseAiff(const std::string &name, TagLib::RIFF::AIFF::File *aiffFile,
        JMetadataBuilder &jBuilder) {
    if (aiffFile->hasID3v2Tag()) {
        if (auto tag = aiffFile->tag()) {
            try {
                jBuilder.setId3v2(*tag);
            } catch (std::exception &e) {
                LOGE("Unable to parse AIFF ID3v2 tag in %s: %s", name.c_str(), e.what());
            }
        }
    }
    return true;
}

bool parseDsf(const std::string &name, TagLib::DSF::File *dsfFile,
        JMetadataBuilder &jBuilder) {
    if (auto tag = dsfFile->tag()) {
        try {
            jBuilder.setId3v2(*tag);
        } catch (std::exception &e) {
            LOGE("Unable to parse DSF ID3v2 tag in %s: %s", name.c_str(), e.what());
        }
    }
    return true;
}

bool parseDsdiff(const std::string &name, TagLib::DSDIFF::File *dsdiffFile,
        JMetadataBuilder &jBuilder) {
    if (dsdiffFile->hasDIINTag()) {
        if (auto diinTag = dsdiffFile->DIINTag()) {
            try {
                jBuilder.setGenericTag(*diinTag);
            } catch (std::exception &e) {
                LOGE("Unable to parse DSDIFF DIIN tag in %s: %s", name.c_str(), e.what());
            }
        }
    }
    if (dsdiffFile->hasID3v2Tag()) {
        if (auto id3Tag = dsdiffFile->ID3v2Tag()) {
            try {
                jBuilder.setId3v2(*id3Tag);
            } catch (std::exception &e) {
                LOGE("Unable to parse DSDIFF ID3v2 tag in %s: %s", name.c_str(), e.what());
            }
        }
    }
    return true;
}

bool parseOggFlac(const std::string &name, TagLib::Ogg::FLAC::File *oggFlacFile,
        JMetadataBuilder &jBuilder) {
    if (auto tag = oggFlacFile->tag()) {
        try {
            jBuilder.setXiph(*tag);
        } catch (std::exception &e) {
            LOGE("Unable to parse Ogg FLAC Xiph comment in %s: %s", name.c_str(), e.what());
        }
    }
    return true;
}

// A minimal implementation of 'detectByContent()' from TagLib,
// limited to the available 'parse..()' functions available here.
// This fixes mostly all parsing problems for formats undetected by
// simple extension based detection, like AAC-in-MP4, but still
// doesn't work for Matroska, as it is not yet supported by TagLib
// see https://github.com/taglib/taglib/pull/1149
// Detects the file type based on the actual content of the stream.
TagLib::File* createFileFromContent(TagLib::IOStream *stream,
        bool readAudioProperties,
        TagLib::AudioProperties::ReadStyle audioPropertiesStyle) {
    TagLib::File *file = nullptr;

    if (TagLib::MPEG::File::isSupported(stream))
        file = new TagLib::MPEG::File(stream, readAudioProperties,
                audioPropertiesStyle);
    else if (TagLib::Ogg::Vorbis::File::isSupported(stream))
        file = new TagLib::Ogg::Vorbis::File(stream, readAudioProperties,
                audioPropertiesStyle);
    else if (TagLib::FLAC::File::isSupported(stream))
        file = new TagLib::FLAC::File(stream, readAudioProperties,
                audioPropertiesStyle);
    else if (TagLib::Ogg::Opus::File::isSupported(stream))
        file = new TagLib::Ogg::Opus::File(stream, readAudioProperties,
                audioPropertiesStyle);
    else if (TagLib::MP4::File::isSupported(stream))
        file = new TagLib::MP4::File(stream, readAudioProperties,
                audioPropertiesStyle);
    else if (TagLib::RIFF::WAV::File::isSupported(stream))
        file = new TagLib::RIFF::WAV::File(stream, readAudioProperties,
                audioPropertiesStyle);
    else if (TagLib::RIFF::AIFF::File::isSupported(stream))
        file = new TagLib::RIFF::AIFF::File(stream, readAudioProperties,
                audioPropertiesStyle);
    else if (TagLib::DSF::File::isSupported(stream))
        file = new TagLib::DSF::File(stream, readAudioProperties,
                audioPropertiesStyle);
    else if (TagLib::DSDIFF::File::isSupported(stream))
        file = new TagLib::DSDIFF::File(stream, readAudioProperties,
                audioPropertiesStyle);
    else if (TagLib::Ogg::FLAC::File::isSupported(stream))
        file = new TagLib::Ogg::FLAC::File(stream, readAudioProperties,
                audioPropertiesStyle);

    // double-check that the potentially created file actually valid.
    if (file) {
        if (file->isValid())
            return file;
        delete file;
    }

    return nullptr;
}

// This dispatcher replaces the previous, order-dependent if-else chain. It uses
// dynamic_cast to identify the file's true type, ensuring the correct parser is
// always called. This also allows the 'parse..()' functions to be simplified by
// accepting a specific file type (e.g., 'MPEG::File*'), removing the need for
// redundant internal checks.
// Accurate container MIME type support is not added, as it did not seem
// necessary, we can rely on SAF and MediaStore implementation for now,
// that works on extension based detection, so we expect users to use
// correct file extensions.
bool dispatchAndParse(const std::string &name, TagLib::File *file,
        JMetadataBuilder &jBuilder) {
    if (auto *mpegFile = dynamic_cast<TagLib::MPEG::File*>(file)) {
        jBuilder.setMimeType("audio/mpeg");
        return parseMpeg(name, mpegFile, jBuilder);
    }
    if (auto *flacFile = dynamic_cast<TagLib::FLAC::File*>(file)) {
        jBuilder.setMimeType("audio/flac");
        return parseFlac(name, flacFile, jBuilder);
    }
    if (auto *opusFile = dynamic_cast<TagLib::Ogg::Opus::File*>(file)) {
        jBuilder.setMimeType("audio/opus");
        return parseOpus(name, opusFile, jBuilder);
    }
    if (auto *vorbisFile = dynamic_cast<TagLib::Ogg::Vorbis::File*>(file)) {
        jBuilder.setMimeType("audio/vorbis");
        return parseVorbis(name, vorbisFile, jBuilder);
    }
    if (auto *wavFile = dynamic_cast<TagLib::RIFF::WAV::File*>(file)) {
        jBuilder.setMimeType("audio/wav");
        return parseWav(name, wavFile, jBuilder);
    }
    if (auto *aiffFile = dynamic_cast<TagLib::RIFF::AIFF::File*>(file)) {
        jBuilder.setMimeType("audio/aiff");
        return parseAiff(name, aiffFile, jBuilder);
    }
    if (auto *dsfFile = dynamic_cast<TagLib::DSF::File*>(file)) {
        jBuilder.setMimeType("audio/dsf");
        return parseDsf(name, dsfFile, jBuilder);
    }
    if (auto *dsdiffFile = dynamic_cast<TagLib::DSDIFF::File*>(file)) {
        jBuilder.setMimeType("audio/dff");
        return parseDsdiff(name, dsdiffFile, jBuilder);
    }
    if (auto *oggFlacFile = dynamic_cast<TagLib::Ogg::FLAC::File*>(file)) {
        jBuilder.setMimeType("audio/flac");
        return parseOggFlac(name, oggFlacFile, jBuilder);
    }
    if (auto *mp4File = dynamic_cast<TagLib::MP4::File*>(file)) {
        // Why are we setting this as default?
        // 'audio/mp4' is not even a codec MIME type.
        jBuilder.setMimeType("audio/mp4");
        if (auto *props =
                dynamic_cast<TagLib::MP4::Properties*>(mp4File->audioProperties())) {
            using Codec = TagLib::MP4::Properties::Codec;
            switch (props->codec()) {
            case Codec::AAC:
                jBuilder.setMimeType("audio/aac");
                break;
            case Codec::ALAC:
                jBuilder.setMimeType("audio/alac");
                break;
            default:
                break;
            }
        }
        return parseMp4(name, mp4File, jBuilder);
    }

    return false;
}

static jobject metadataResultSuccess(JNIEnv *env, jobject metadata) {
    const JniCache &cache = getJniCache(env);
    return env->NewObject(cache.resultSuccessClass, cache.resultSuccessInit, metadata);
}

static jobject metadataResultNoMetadata(JNIEnv *env) {
    return env->NewLocalRef(getJniCache(env).resultNoMetadataInstance);
}

static jobject metadataResultNotAudio(JNIEnv *env) {
    return env->NewLocalRef(getJniCache(env).resultNotAudioInstance);
}

static jobject metadataResultProviderFailed(JNIEnv *env) {
    return env->NewLocalRef(getJniCache(env).resultProviderFailedInstance);
}

class NativeFdStream final : public TagLib::IOStream {
public:
    NativeFdStream(std::string name, int fd)
        : name_(std::move(name)), fd_(fd) {
        if (fd_ < 0) return;
        struct stat st{};
        if (::fstat(fd_, &st) != 0 || !S_ISREG(st.st_mode)) {
            return;
        }
        length_ = static_cast<TagLib::offset_t>(st.st_size);
        if (length_ > 0) {
            ssize_t probe = ::pread(fd_, buf_.data(), std::min<size_t>(buf_.size(), static_cast<size_t>(length_)), 0);
            if (probe < 0) {
                return;
            }
            bufStart_ = 0;
            bufValid_ = static_cast<size_t>(probe);
        }
        open_ = true;
    }

    TagLib::FileName name() const override {
        return name_.c_str();
    }

    TagLib::ByteVector readBlock(size_t length) override {
        if (!open_ || length == 0 || pos_ >= length_) {
            return {};
        }
        const size_t avail = static_cast<size_t>(length_ - pos_);
        const size_t toRead = std::min(length, avail);
        TagLib::ByteVector out(static_cast<unsigned int>(toRead), 0);
        char *dst = out.data();
        size_t copied = 0;

        while (copied < toRead) {
            const TagLib::offset_t curPos = pos_ + static_cast<TagLib::offset_t>(copied);
            if (curPos >= bufStart_ && curPos < bufStart_ + static_cast<TagLib::offset_t>(bufValid_)) {
                const size_t bufOff = static_cast<size_t>(curPos - bufStart_);
                const size_t chunk = std::min(toRead - copied, bufValid_ - bufOff);
                std::memcpy(dst + copied, buf_.data() + bufOff, chunk);
                copied += chunk;
                continue;
            }
            const size_t rem = toRead - copied;
            if (rem >= buf_.size()) {
                ssize_t n;
                do {
                    n = ::pread(fd_, dst + copied, rem, static_cast<off_t>(curPos));
                } while (n < 0 && errno == EINTR);
                if (n <= 0) break;
                copied += static_cast<size_t>(n);
            } else {
                ssize_t n;
                do {
                    n = ::pread(fd_, buf_.data(), buf_.size(), static_cast<off_t>(curPos));
                } while (n < 0 && errno == EINTR);
                if (n <= 0) break;
                bufStart_ = curPos;
                bufValid_ = static_cast<size_t>(n);
            }
        }

        if (copied < toRead) {
            out.resize(static_cast<unsigned int>(copied));
        }
        pos_ += static_cast<TagLib::offset_t>(copied);
        return out;
    }

    void writeBlock(const TagLib::ByteVector &) override {
        throw std::runtime_error("Not implemented");
    }

    void insert(const TagLib::ByteVector &, TagLib::offset_t, size_t) override {
        throw std::runtime_error("Not implemented");
    }

    void removeBlock(TagLib::offset_t, size_t) override {
        throw std::runtime_error("Not implemented");
    }

    bool readOnly() const override { return true; }
    bool isOpen() const override { return open_; }

    void seek(TagLib::offset_t offset, Position p) override {
        if (!open_) return;
        TagLib::offset_t next = pos_;
        switch (p) {
            case Beginning: next = offset; break;
            case Current: next = pos_ + offset; break;
            case End: next = length_ + offset; break;
        }
        pos_ = std::clamp<TagLib::offset_t>(next, 0, length_);
    }

    void clear() override {}
    TagLib::offset_t tell() const override { return pos_; }
    TagLib::offset_t length() override { return length_; }

    void truncate(TagLib::offset_t) override {
        throw std::runtime_error("Not implemented");
    }

private:
    std::string name_;
    int fd_ = -1;
    bool open_ = false;
    TagLib::offset_t length_ = 0;
    TagLib::offset_t pos_ = 0;
    TagLib::offset_t bufStart_ = -1;
    size_t bufValid_ = 0;
    std::array<unsigned char, 32 * 1024> buf_{};
};

static jobject parseStream(JNIEnv *env, const std::string &name, TagLib::IOStream &stream) {
    TagLib::File *overriddenFile = nullptr;
    try {
        TagLib::FileRef fileRef {&stream, true, TagLib::AudioProperties::Average};
        TagLib::File *fileToUse = fileRef.file();
        bool needsOverride = (fileToUse == nullptr ||
                fileToUse->audioProperties() == nullptr ||
                fileToUse->audioProperties()->lengthInSeconds() == 0);
        if (needsOverride) {
            LOGD("FileRef result for %s is null or suspicious (duration=0). Forcing content scan.", name.c_str());
            stream.seek(0, TagLib::IOStream::Beginning);
            overriddenFile = createFileFromContent(&stream, true, TagLib::AudioProperties::Average);
            if (overriddenFile != nullptr &&
                    overriddenFile->audioProperties() != nullptr &&
                    (fileToUse == nullptr ||
                        overriddenFile->audioProperties()->lengthInSeconds() > 0))
            {
                LOGD("Content scan successful. Overriding FileRef result for %s.", name.c_str());
                fileToUse = overriddenFile;
            } else {
                delete overriddenFile;
                overriddenFile = nullptr;
            }
        }
        if (fileToUse == nullptr) {
            delete overriddenFile;
            return metadataResultNotAudio(env);
        }
        if (fileToUse->audioProperties() == nullptr) {
            LOGE("No audio properties for %s", name.c_str());
            delete overriddenFile;
            return metadataResultNoMetadata(env);
        }
        JMetadataBuilder jBuilder {env};
        jBuilder.setProperties(fileToUse->audioProperties());

        if (!dispatchAndParse(name, fileToUse, jBuilder)) {
            LOGE("File format in %s is not supported by any parser.", name.c_str());
            delete overriddenFile;
            return metadataResultNotAudio(env);
        }
        JObjectRef jMetadata {env, jBuilder.build()};
        delete overriddenFile;
        return metadataResultSuccess(env, *jMetadata);
    } catch (std::exception &e) {
        checkAndClearJniException(env, "parseStream(std::exception)");
        LOGE("Unable to parse metadata in %s: %s", name.c_str(), e.what());
        delete overriddenFile;
        return metadataResultProviderFailed(env);
    } catch (...) {
        checkAndClearJniException(env, "parseStream(unknown)");
        LOGE("Unable to parse metadata in %s: unknown native exception", name.c_str());
        delete overriddenFile;
        return metadataResultProviderFailed(env);
    }
}

extern "C" JNIEXPORT jobject JNICALL
Java_org_oxycblt_musikr_metadata_TagLibJNI_openNative(JNIEnv *env,
        jobject /* this */,
        jobject inputStream) {
    std::string name = "unknown file";
    try {
        JInputStream jStream {env, inputStream};
        name = jStream.name();
        return parseStream(env, name, jStream);
    } catch (std::exception &e) {
        checkAndClearJniException(env, "openNative(std::exception)");
        LOGE("Unable to open stream in %s: %s", name.c_str(), e.what());
        return metadataResultProviderFailed(env);
    } catch (...) {
        checkAndClearJniException(env, "openNative(unknown)");
        LOGE("Unable to open stream in %s: unknown native exception", name.c_str());
        return metadataResultProviderFailed(env);
    }
}

extern "C" JNIEXPORT jobject JNICALL
Java_org_oxycblt_musikr_metadata_TagLibJNI_openNativeFd(JNIEnv *env,
        jobject /* this */,
        jstring jName,
        jint fd) {
    std::string name = "unknown file";
    try {
        if (jName != nullptr) {
            JStringRef nameRef { env, jName };
            name = nameRef.copy().toCString(true);
        }
        NativeFdStream fdStream { name, static_cast<int>(fd) };
        if (!fdStream.isOpen()) {
            return nullptr;
        }
        return parseStream(env, name, fdStream);
    } catch (std::exception &e) {
        checkAndClearJniException(env, "openNativeFd(std::exception)");
        LOGE("Unable to open fd stream in %s: %s", name.c_str(), e.what());
        return metadataResultProviderFailed(env);
    } catch (...) {
        checkAndClearJniException(env, "openNativeFd(unknown)");
        LOGE("Unable to open fd stream in %s: unknown native exception", name.c_str());
        return metadataResultProviderFailed(env);
    }
}
