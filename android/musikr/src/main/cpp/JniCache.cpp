#include "JniCache.h"
#include "util.h"
#include <mutex>

namespace {
JniCache g_cache{};
std::mutex g_cacheInitMutex;

jclass cacheGlobalClass(JNIEnv *env, const char *name) {
    jclass local = env->FindClass(name);
    if (local == nullptr) {
        checkAndClearJniException(env, name);
        return nullptr;
    }
    jclass global = reinterpret_cast<jclass>(env->NewGlobalRef(local));
    env->DeleteLocalRef(local);
    return global;
}

jobject cacheSingletonInstance(JNIEnv *env, const char *name) {
    jclass local = env->FindClass(name);
    if (local == nullptr) {
        checkAndClearJniException(env, name);
        return nullptr;
    }
    std::string sig = std::string("L") + name + ";";
    jfieldID field = env->GetStaticFieldID(local, "INSTANCE", sig.c_str());
    if (field == nullptr) {
        env->DeleteLocalRef(local);
        checkAndClearJniException(env, name);
        return nullptr;
    }
    jobject localObj = env->GetStaticObjectField(local, field);
    env->DeleteLocalRef(local);
    if (localObj == nullptr) {
        checkAndClearJniException(env, name);
        return nullptr;
    }
    jobject globalObj = env->NewGlobalRef(localObj);
    env->DeleteLocalRef(localObj);
    return globalObj;
}
} // namespace

bool initJniCache(JNIEnv *env) {
    std::lock_guard<std::mutex> lock(g_cacheInitMutex);
    if (g_cache.initialized) return true;
    if (env == nullptr) return false;

    g_cache.nativeTagMapClass = cacheGlobalClass(env, "org/oxycblt/musikr/metadata/NativeTagMap");
    if (!g_cache.nativeTagMapClass) return false;
    g_cache.nativeTagMapInit = env->GetMethodID(g_cache.nativeTagMapClass, "<init>", "()V");
    g_cache.nativeTagMapAddIdSingle = env->GetMethodID(g_cache.nativeTagMapClass, "addID", "(Ljava/lang/String;Ljava/lang/String;)V");
    g_cache.nativeTagMapAddIdList = env->GetMethodID(g_cache.nativeTagMapClass, "addID", "(Ljava/lang/String;Ljava/util/List;)V");
    g_cache.nativeTagMapAddCustomSingle = env->GetMethodID(g_cache.nativeTagMapClass, "addCustom", "(Ljava/lang/String;Ljava/lang/String;)V");
    g_cache.nativeTagMapAddCustomList = env->GetMethodID(g_cache.nativeTagMapClass, "addCustom", "(Ljava/lang/String;Ljava/util/List;)V");
    g_cache.nativeTagMapAddCombinedSingle = env->GetMethodID(g_cache.nativeTagMapClass, "addCombined", "(Ljava/lang/String;Ljava/lang/String;Ljava/lang/String;)V");
    g_cache.nativeTagMapAddCombinedList = env->GetMethodID(g_cache.nativeTagMapClass, "addCombined", "(Ljava/lang/String;Ljava/lang/String;Ljava/util/List;)V");
    g_cache.nativeTagMapGetObject = env->GetMethodID(g_cache.nativeTagMapClass, "getObject", "()Ljava/util/Map;");

    g_cache.arrayListClass = cacheGlobalClass(env, "java/util/ArrayList");
    if (!g_cache.arrayListClass) return false;
    g_cache.arrayListInit = env->GetMethodID(g_cache.arrayListClass, "<init>", "()V");
    g_cache.arrayListAdd = env->GetMethodID(g_cache.arrayListClass, "add", "(Ljava/lang/Object;)Z");

    g_cache.propertiesClass = cacheGlobalClass(env, "org/oxycblt/musikr/metadata/Properties");
    if (!g_cache.propertiesClass) return false;
    g_cache.propertiesInit = env->GetMethodID(g_cache.propertiesClass, "<init>", "(Ljava/lang/String;JII)V");

    g_cache.metadataClass = cacheGlobalClass(env, "org/oxycblt/musikr/metadata/Metadata");
    if (!g_cache.metadataClass) return false;
    g_cache.metadataInit = env->GetMethodID(
        g_cache.metadataClass,
        "<init>",
        "(Ljava/util/Map;Ljava/util/Map;Ljava/util/Map;[BLorg/oxycblt/musikr/metadata/Properties;)V");

    g_cache.resultSuccessClass = cacheGlobalClass(env, "org/oxycblt/musikr/metadata/MetadataResult$Success");
    if (!g_cache.resultSuccessClass) return false;
    g_cache.resultSuccessInit = env->GetMethodID(
        g_cache.resultSuccessClass,
        "<init>",
        "(Lorg/oxycblt/musikr/metadata/Metadata;)V");

    g_cache.resultNoMetadataInstance = cacheSingletonInstance(env, "org/oxycblt/musikr/metadata/MetadataResult$NoMetadata");
    g_cache.resultNotAudioInstance = cacheSingletonInstance(env, "org/oxycblt/musikr/metadata/MetadataResult$NotAudio");
    g_cache.resultProviderFailedInstance = cacheSingletonInstance(env, "org/oxycblt/musikr/metadata/MetadataResult$ProviderFailed");

    g_cache.nativeInputStreamClass = cacheGlobalClass(env, "org/oxycblt/musikr/metadata/NativeInputStream");
    if (!g_cache.nativeInputStreamClass) return false;
    g_cache.nisName = env->GetMethodID(g_cache.nativeInputStreamClass, "name", "()Ljava/lang/String;");
    g_cache.nisReadBlock = env->GetMethodID(g_cache.nativeInputStreamClass, "readBlock", "(Ljava/nio/ByteBuffer;)I");
    g_cache.nisIsOpen = env->GetMethodID(g_cache.nativeInputStreamClass, "isOpen", "()Z");
    g_cache.nisSeekBeginning = env->GetMethodID(g_cache.nativeInputStreamClass, "seekFromBeginning", "(J)Z");
    g_cache.nisSeekCurrent = env->GetMethodID(g_cache.nativeInputStreamClass, "seekFromCurrent", "(J)Z");
    g_cache.nisSeekEnd = env->GetMethodID(g_cache.nativeInputStreamClass, "seekFromEnd", "(J)Z");
    g_cache.nisTell = env->GetMethodID(g_cache.nativeInputStreamClass, "tell", "()J");
    g_cache.nisLength = env->GetMethodID(g_cache.nativeInputStreamClass, "length", "()J");

    if (checkAndClearJniException(env, "initJniCache")) {
        return false;
    }
    g_cache.initialized =
        g_cache.nativeTagMapInit != nullptr &&
        g_cache.arrayListInit != nullptr &&
        g_cache.propertiesInit != nullptr &&
        g_cache.metadataInit != nullptr &&
        g_cache.resultSuccessInit != nullptr &&
        g_cache.resultNoMetadataInstance != nullptr &&
        g_cache.resultNotAudioInstance != nullptr &&
        g_cache.resultProviderFailedInstance != nullptr &&
        g_cache.nisName != nullptr;
    return g_cache.initialized;
}

const JniCache &getJniCache(JNIEnv *env) {
    if (!g_cache.initialized) {
        initJniCache(env);
    }
    return g_cache;
}

JNIEXPORT jint JNICALL JNI_OnLoad(JavaVM *vm, void *) {
    JNIEnv *env = nullptr;
    if (vm->GetEnv(reinterpret_cast<void **>(&env), JNI_VERSION_1_6) != JNI_OK || env == nullptr) {
        return JNI_VERSION_1_6;
    }
    initJniCache(env);
    return JNI_VERSION_1_6;
}
