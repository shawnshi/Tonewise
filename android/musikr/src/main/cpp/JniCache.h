#ifndef AUXIO_JNI_CACHE_H
#define AUXIO_JNI_CACHE_H

#include <jni.h>

struct JniCache {
    jclass nativeTagMapClass = nullptr;
    jmethodID nativeTagMapInit = nullptr;
    jmethodID nativeTagMapAddIdSingle = nullptr;
    jmethodID nativeTagMapAddIdList = nullptr;
    jmethodID nativeTagMapAddCustomSingle = nullptr;
    jmethodID nativeTagMapAddCustomList = nullptr;
    jmethodID nativeTagMapAddCombinedSingle = nullptr;
    jmethodID nativeTagMapAddCombinedList = nullptr;
    jmethodID nativeTagMapGetObject = nullptr;

    jclass arrayListClass = nullptr;
    jmethodID arrayListInit = nullptr;
    jmethodID arrayListAdd = nullptr;

    jclass propertiesClass = nullptr;
    jmethodID propertiesInit = nullptr;

    jclass metadataClass = nullptr;
    jmethodID metadataInit = nullptr;

    jclass resultSuccessClass = nullptr;
    jmethodID resultSuccessInit = nullptr;

    jobject resultNoMetadataInstance = nullptr;
    jobject resultNotAudioInstance = nullptr;
    jobject resultProviderFailedInstance = nullptr;

    jclass nativeInputStreamClass = nullptr;
    jmethodID nisName = nullptr;
    jmethodID nisReadBlock = nullptr;
    jmethodID nisIsOpen = nullptr;
    jmethodID nisSeekBeginning = nullptr;
    jmethodID nisSeekCurrent = nullptr;
    jmethodID nisSeekEnd = nullptr;
    jmethodID nisTell = nullptr;
    jmethodID nisLength = nullptr;

    bool initialized = false;
};

const JniCache &getJniCache(JNIEnv *env);
bool initJniCache(JNIEnv *env);

#endif // AUXIO_JNI_CACHE_H
