#include <CoreAudio/AudioServerPlugIn.h>
#include <CoreFoundation/CoreFoundation.h>
#include <mach/mach_time.h>
#include <pthread.h>
#include <stddef.h>
#include <stdint.h>
#include <string.h>

enum {
    kObjectID_PlugIn = kAudioObjectPlugInObject,
    kObjectID_Device = 2,
    kObjectID_Stream_Output = 3
};

enum {
    kChangeAction_SetSampleRate = 1
};

#define kPlugIn_Manufacturer CFSTR("CaptureViewer")
#define kDevice_Name CFSTR("CaptureViewer Silent Output")
#define kDevice_UID CFSTR("com.derricktreul.CaptureViewer.SilentOutput.device")
#define kDevice_ModelUID CFSTR("com.derricktreul.CaptureViewer.SilentOutput.model")

#define kDevice_RingBufferSize 16384U
#define kDevice_NumChannels 2U
#define kDevice_BitsPerChannel 32U
#define kDevice_BytesPerFrame (kDevice_NumChannels * (kDevice_BitsPerChannel / 8U))

// Factory UUID: A8F24C10-5E3B-4B9A-9D1C-7E6F4A2B8C01
#define kCaptureViewerSink_FactoryUUID \
    CFUUIDGetConstantUUIDWithBytes(NULL, \
        0xA8, 0xF2, 0x4C, 0x10, 0x5E, 0x3B, 0x4B, 0x9A, \
        0x9D, 0x1C, 0x7E, 0x6F, 0x4A, 0x2B, 0x8C, 0x01)

static const Float64 kSupportedSampleRates[3] = {44100.0, 48000.0, 96000.0};

static pthread_mutex_t gPlugIn_Mutex = PTHREAD_MUTEX_INITIALIZER;
static UInt32 gPlugIn_RefCount = 0;
static AudioServerPlugInHostRef gPlugIn_Host = NULL;

static Float64 gDevice_SampleRate = 48000.0;
static UInt32 gDevice_IOClientCount = 0;
static Float64 gDevice_HostTicksPerFrame = 0.0;
static UInt64 gDevice_AnchorHostTime = 0;
static UInt64 gDevice_ClockSeed = 1;

static AudioServerPlugInDriverInterface gAudioServerPlugInDriverInterface;
static AudioServerPlugInDriverInterface* gAudioServerPlugInDriverInterfacePtr = &gAudioServerPlugInDriverInterface;

// MARK: - Helpers

static Boolean IsSupportedSampleRate(Float64 sampleRate) {
    for (size_t i = 0; i < 3; ++i) {
        if (sampleRate == kSupportedSampleRates[i]) {
            return true;
        }
    }
    return false;
}

static void FillStreamDescription(AudioStreamBasicDescription* outDesc, Float64 sampleRate) {
    memset(outDesc, 0, sizeof(*outDesc));
    outDesc->mSampleRate = sampleRate;
    outDesc->mFormatID = kAudioFormatLinearPCM;
    outDesc->mFormatFlags = kAudioFormatFlagIsFloat | kAudioFormatFlagsNativeEndian | kAudioFormatFlagIsPacked;
    outDesc->mBytesPerPacket = kDevice_BytesPerFrame;
    outDesc->mFramesPerPacket = 1;
    outDesc->mBytesPerFrame = kDevice_BytesPerFrame;
    outDesc->mChannelsPerFrame = kDevice_NumChannels;
    outDesc->mBitsPerChannel = kDevice_BitsPerChannel;
}

static void UpdateHostTicksPerFrameLocked(void) {
    struct mach_timebase_info timebase;
    mach_timebase_info(&timebase);
    Float64 hostClockFreq = ((Float64)timebase.denom / (Float64)timebase.numer) * 1000000000.0;
    gDevice_HostTicksPerFrame = hostClockFreq / gDevice_SampleRate;
}

static OSStatus WritePropertyValue(
    UInt32 inDataSize,
    UInt32* outDataSize,
    void* outData,
    const void* valuePtr,
    UInt32 valueSize
) {
    if (inDataSize < valueSize) {
        return kAudioHardwareBadPropertySizeError;
    }
    memcpy(outData, valuePtr, valueSize);
    *outDataSize = valueSize;
    return kAudioHardwareNoError;
}

static OSStatus WriteCFStringProperty(
    UInt32 inDataSize,
    UInt32* outDataSize,
    void* outData,
    CFStringRef value
) {
    if (inDataSize < sizeof(CFStringRef)) {
        return kAudioHardwareBadPropertySizeError;
    }
    CFRetain(value);
    *((CFStringRef*)outData) = value;
    *outDataSize = sizeof(CFStringRef);
    return kAudioHardwareNoError;
}

// MARK: - IUnknown

static HRESULT STDMETHODCALLTYPE Sink_QueryInterface(void* inDriver, REFIID inUUID, LPVOID* outInterface) {
    (void)inDriver;
    if (outInterface == NULL) {
        return E_POINTER;
    }

    CFUUIDRef requestedUUID = CFUUIDCreateFromUUIDBytes(NULL, inUUID);
    if (requestedUUID == NULL) {
        *outInterface = NULL;
        return E_NOINTERFACE;
    }

    Boolean matched = CFEqual(requestedUUID, IUnknownUUID) ||
                      CFEqual(requestedUUID, kAudioServerPlugInDriverInterfaceUUID);
    CFRelease(requestedUUID);

    if (matched) {
        pthread_mutex_lock(&gPlugIn_Mutex);
        ++gPlugIn_RefCount;
        pthread_mutex_unlock(&gPlugIn_Mutex);
        *outInterface = &gAudioServerPlugInDriverInterfacePtr;
        return S_OK;
    }

    *outInterface = NULL;
    return E_NOINTERFACE;
}

static ULONG STDMETHODCALLTYPE Sink_AddRef(void* inDriver) {
    (void)inDriver;
    pthread_mutex_lock(&gPlugIn_Mutex);
    ULONG count = ++gPlugIn_RefCount;
    pthread_mutex_unlock(&gPlugIn_Mutex);
    return count;
}

static ULONG STDMETHODCALLTYPE Sink_Release(void* inDriver) {
    (void)inDriver;
    pthread_mutex_lock(&gPlugIn_Mutex);
    ULONG count = (gPlugIn_RefCount > 0) ? --gPlugIn_RefCount : 0;
    pthread_mutex_unlock(&gPlugIn_Mutex);
    return count;
}

// MARK: - Basic Operations

static OSStatus STDMETHODCALLTYPE Sink_Initialize(
    AudioServerPlugInDriverRef inDriver,
    AudioServerPlugInHostRef inHost
) {
    (void)inDriver;
    pthread_mutex_lock(&gPlugIn_Mutex);
    gPlugIn_Host = inHost;
    UpdateHostTicksPerFrameLocked();
    gDevice_AnchorHostTime = mach_absolute_time();
    pthread_mutex_unlock(&gPlugIn_Mutex);
    return kAudioHardwareNoError;
}

static OSStatus STDMETHODCALLTYPE Sink_CreateDevice(
    AudioServerPlugInDriverRef inDriver,
    CFDictionaryRef inDescription,
    const AudioServerPlugInClientInfo* inClientInfo,
    AudioObjectID* outDeviceObjectID
) {
    (void)inDriver;
    (void)inDescription;
    (void)inClientInfo;
    (void)outDeviceObjectID;
    return kAudioHardwareUnsupportedOperationError;
}

static OSStatus STDMETHODCALLTYPE Sink_DestroyDevice(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inDeviceObjectID
) {
    (void)inDriver;
    (void)inDeviceObjectID;
    return kAudioHardwareUnsupportedOperationError;
}

static OSStatus STDMETHODCALLTYPE Sink_AddDeviceClient(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inDeviceObjectID,
    const AudioServerPlugInClientInfo* inClientInfo
) {
    (void)inDriver;
    (void)inDeviceObjectID;
    (void)inClientInfo;
    return kAudioHardwareNoError;
}

static OSStatus STDMETHODCALLTYPE Sink_RemoveDeviceClient(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inDeviceObjectID,
    const AudioServerPlugInClientInfo* inClientInfo
) {
    (void)inDriver;
    (void)inDeviceObjectID;
    (void)inClientInfo;
    return kAudioHardwareNoError;
}

static OSStatus STDMETHODCALLTYPE Sink_PerformDeviceConfigurationChange(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inDeviceObjectID,
    UInt64 inChangeAction,
    void* inChangeInfo
) {
    (void)inDriver;
    if (inDeviceObjectID != kObjectID_Device) {
        return kAudioHardwareBadObjectError;
    }

    if (inChangeAction == kChangeAction_SetSampleRate) {
        Float64 newRate = (Float64)(uintptr_t)inChangeInfo;
        if (!IsSupportedSampleRate(newRate)) {
            return kAudioDeviceUnsupportedFormatError;
        }

        pthread_mutex_lock(&gPlugIn_Mutex);
        gDevice_SampleRate = newRate;
        UpdateHostTicksPerFrameLocked();
        gDevice_AnchorHostTime = mach_absolute_time();
        ++gDevice_ClockSeed;
        AudioServerPlugInHostRef host = gPlugIn_Host;
        pthread_mutex_unlock(&gPlugIn_Mutex);

        if (host != NULL) {
            AudioObjectPropertyAddress deviceAddr = {
                kAudioDevicePropertyNominalSampleRate,
                kAudioObjectPropertyScopeGlobal,
                kAudioObjectPropertyElementMain
            };
            host->PropertiesChanged(host, kObjectID_Device, 1, &deviceAddr);

            AudioObjectPropertyAddress streamAddrs[2] = {
                {kAudioStreamPropertyVirtualFormat, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain},
                {kAudioStreamPropertyPhysicalFormat, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain}
            };
            host->PropertiesChanged(host, kObjectID_Stream_Output, 2, streamAddrs);
        }
    }

    return kAudioHardwareNoError;
}

static OSStatus STDMETHODCALLTYPE Sink_AbortDeviceConfigurationChange(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inDeviceObjectID,
    UInt64 inChangeAction,
    void* inChangeInfo
) {
    (void)inDriver;
    (void)inDeviceObjectID;
    (void)inChangeAction;
    (void)inChangeInfo;
    return kAudioHardwareNoError;
}

// MARK: - Property Operations: PlugIn

static Boolean PlugIn_HasProperty(const AudioObjectPropertyAddress* inAddress) {
    switch (inAddress->mSelector) {
        case kAudioObjectPropertyBaseClass:
        case kAudioObjectPropertyClass:
        case kAudioObjectPropertyOwner:
        case kAudioObjectPropertyManufacturer:
        case kAudioObjectPropertyOwnedObjects:
        case kAudioPlugInPropertyDeviceList:
        case kAudioPlugInPropertyTranslateUIDToDevice:
        case kAudioPlugInPropertyResourceBundle:
            return true;
        default:
            return false;
    }
}

static OSStatus PlugIn_GetPropertyDataSize(
    const AudioObjectPropertyAddress* inAddress,
    UInt32* outDataSize
) {
    switch (inAddress->mSelector) {
        case kAudioObjectPropertyBaseClass:
        case kAudioObjectPropertyClass:
        case kAudioObjectPropertyOwner:
            *outDataSize = sizeof(AudioClassID);
            return kAudioHardwareNoError;
        case kAudioObjectPropertyManufacturer:
        case kAudioPlugInPropertyResourceBundle:
            *outDataSize = sizeof(CFStringRef);
            return kAudioHardwareNoError;
        case kAudioObjectPropertyOwnedObjects:
        case kAudioPlugInPropertyDeviceList:
            *outDataSize = (inAddress->mScope == kAudioObjectPropertyScopeInput) ? 0 : sizeof(AudioObjectID);
            return kAudioHardwareNoError;
        case kAudioPlugInPropertyTranslateUIDToDevice:
            *outDataSize = sizeof(AudioObjectID);
            return kAudioHardwareNoError;
        default:
            return kAudioHardwareUnknownPropertyError;
    }
}

static OSStatus PlugIn_GetPropertyData(
    const AudioObjectPropertyAddress* inAddress,
    UInt32 inQualifierDataSize,
    const void* inQualifierData,
    UInt32 inDataSize,
    UInt32* outDataSize,
    void* outData
) {
    switch (inAddress->mSelector) {
        case kAudioObjectPropertyBaseClass: {
            AudioClassID val = kAudioObjectClassID;
            return WritePropertyValue(inDataSize, outDataSize, outData, &val, sizeof(val));
        }
        case kAudioObjectPropertyClass: {
            AudioClassID val = kAudioPlugInClassID;
            return WritePropertyValue(inDataSize, outDataSize, outData, &val, sizeof(val));
        }
        case kAudioObjectPropertyOwner: {
            AudioObjectID val = kAudioObjectUnknown;
            return WritePropertyValue(inDataSize, outDataSize, outData, &val, sizeof(val));
        }
        case kAudioObjectPropertyManufacturer:
            return WriteCFStringProperty(inDataSize, outDataSize, outData, kPlugIn_Manufacturer);
        case kAudioPlugInPropertyResourceBundle:
            return WriteCFStringProperty(inDataSize, outDataSize, outData, CFSTR(""));
        case kAudioObjectPropertyOwnedObjects:
        case kAudioPlugInPropertyDeviceList: {
            if (inAddress->mScope == kAudioObjectPropertyScopeInput) {
                *outDataSize = 0;
                return kAudioHardwareNoError;
            }
            AudioObjectID devID = kObjectID_Device;
            return WritePropertyValue(inDataSize, outDataSize, outData, &devID, sizeof(devID));
        }
        case kAudioPlugInPropertyTranslateUIDToDevice: {
            if (inQualifierDataSize < sizeof(CFStringRef) || inQualifierData == NULL) {
                return kAudioHardwareBadPropertySizeError;
            }
            CFStringRef uid = *((const CFStringRef*)inQualifierData);
            AudioObjectID devID = (uid != NULL && CFEqual(uid, kDevice_UID)) ? kObjectID_Device : kAudioObjectUnknown;
            return WritePropertyValue(inDataSize, outDataSize, outData, &devID, sizeof(devID));
        }
        default:
            return kAudioHardwareUnknownPropertyError;
    }
}

// MARK: - Property Operations: Device

static Boolean Device_HasProperty(const AudioObjectPropertyAddress* inAddress) {
    switch (inAddress->mSelector) {
        case kAudioObjectPropertyBaseClass:
        case kAudioObjectPropertyClass:
        case kAudioObjectPropertyOwner:
        case kAudioObjectPropertyName:
        case kAudioObjectPropertyManufacturer:
        case kAudioObjectPropertyOwnedObjects:
        case kAudioDevicePropertyDeviceUID:
        case kAudioDevicePropertyModelUID:
        case kAudioDevicePropertyTransportType:
        case kAudioDevicePropertyRelatedDevices:
        case kAudioDevicePropertyClockDomain:
        case kAudioDevicePropertyDeviceIsAlive:
        case kAudioDevicePropertyDeviceIsRunning:
        case kAudioDevicePropertyDeviceCanBeDefaultDevice:
        case kAudioDevicePropertyDeviceCanBeDefaultSystemDevice:
        case kAudioDevicePropertyLatency:
        case kAudioDevicePropertyStreams:
        case kAudioObjectPropertyControlList:
        case kAudioDevicePropertySafetyOffset:
        case kAudioDevicePropertyNominalSampleRate:
        case kAudioDevicePropertyAvailableNominalSampleRates:
        case kAudioDevicePropertyIsHidden:
        case kAudioDevicePropertyZeroTimeStampPeriod:
            return true;
        case kAudioDevicePropertyPreferredChannelsForStereo:
        case kAudioDevicePropertyPreferredChannelLayout:
            return inAddress->mScope == kAudioObjectPropertyScopeOutput ||
                   inAddress->mScope == kAudioObjectPropertyScopeGlobal;
        default:
            return false;
    }
}

static OSStatus Device_IsPropertySettable(
    const AudioObjectPropertyAddress* inAddress,
    Boolean* outIsSettable
) {
    if (inAddress->mSelector == kAudioDevicePropertyNominalSampleRate) {
        *outIsSettable = true;
        return kAudioHardwareNoError;
    }
    if (Device_HasProperty(inAddress)) {
        *outIsSettable = false;
        return kAudioHardwareNoError;
    }
    return kAudioHardwareUnknownPropertyError;
}

static OSStatus Device_GetPropertyDataSize(
    const AudioObjectPropertyAddress* inAddress,
    UInt32* outDataSize
) {
    switch (inAddress->mSelector) {
        case kAudioObjectPropertyBaseClass:
        case kAudioObjectPropertyClass:
        case kAudioObjectPropertyOwner:
            *outDataSize = sizeof(AudioClassID);
            return kAudioHardwareNoError;
        case kAudioObjectPropertyName:
        case kAudioObjectPropertyManufacturer:
        case kAudioDevicePropertyDeviceUID:
        case kAudioDevicePropertyModelUID:
            *outDataSize = sizeof(CFStringRef);
            return kAudioHardwareNoError;
        case kAudioObjectPropertyOwnedObjects:
        case kAudioDevicePropertyStreams:
            *outDataSize = (inAddress->mScope == kAudioObjectPropertyScopeInput) ? 0 : sizeof(AudioObjectID);
            return kAudioHardwareNoError;
        case kAudioDevicePropertyRelatedDevices:
            *outDataSize = sizeof(AudioObjectID);
            return kAudioHardwareNoError;
        case kAudioObjectPropertyControlList:
            *outDataSize = 0;
            return kAudioHardwareNoError;
        case kAudioDevicePropertyTransportType:
        case kAudioDevicePropertyClockDomain:
        case kAudioDevicePropertyDeviceIsAlive:
        case kAudioDevicePropertyDeviceIsRunning:
        case kAudioDevicePropertyDeviceCanBeDefaultDevice:
        case kAudioDevicePropertyDeviceCanBeDefaultSystemDevice:
        case kAudioDevicePropertyLatency:
        case kAudioDevicePropertySafetyOffset:
        case kAudioDevicePropertyIsHidden:
        case kAudioDevicePropertyZeroTimeStampPeriod:
            *outDataSize = sizeof(UInt32);
            return kAudioHardwareNoError;
        case kAudioDevicePropertyNominalSampleRate:
            *outDataSize = sizeof(Float64);
            return kAudioHardwareNoError;
        case kAudioDevicePropertyAvailableNominalSampleRates:
            *outDataSize = sizeof(AudioValueRange) * 3U;
            return kAudioHardwareNoError;
        case kAudioDevicePropertyPreferredChannelsForStereo:
            if (inAddress->mScope == kAudioObjectPropertyScopeInput) {
                return kAudioHardwareUnknownPropertyError;
            }
            *outDataSize = sizeof(UInt32) * 2U;
            return kAudioHardwareNoError;
        case kAudioDevicePropertyPreferredChannelLayout:
            if (inAddress->mScope == kAudioObjectPropertyScopeInput) {
                return kAudioHardwareUnknownPropertyError;
            }
            *outDataSize = (UInt32)offsetof(AudioChannelLayout, mChannelDescriptions);
            return kAudioHardwareNoError;
        default:
            return kAudioHardwareUnknownPropertyError;
    }
}

static OSStatus Device_GetPropertyData(
    const AudioObjectPropertyAddress* inAddress,
    UInt32 inDataSize,
    UInt32* outDataSize,
    void* outData
) {
    switch (inAddress->mSelector) {
        case kAudioObjectPropertyBaseClass: {
            AudioClassID val = kAudioObjectClassID;
            return WritePropertyValue(inDataSize, outDataSize, outData, &val, sizeof(val));
        }
        case kAudioObjectPropertyClass: {
            AudioClassID val = kAudioDeviceClassID;
            return WritePropertyValue(inDataSize, outDataSize, outData, &val, sizeof(val));
        }
        case kAudioObjectPropertyOwner: {
            AudioObjectID val = kObjectID_PlugIn;
            return WritePropertyValue(inDataSize, outDataSize, outData, &val, sizeof(val));
        }
        case kAudioObjectPropertyName:
            return WriteCFStringProperty(inDataSize, outDataSize, outData, kDevice_Name);
        case kAudioObjectPropertyManufacturer:
            return WriteCFStringProperty(inDataSize, outDataSize, outData, kPlugIn_Manufacturer);
        case kAudioDevicePropertyDeviceUID:
            return WriteCFStringProperty(inDataSize, outDataSize, outData, kDevice_UID);
        case kAudioDevicePropertyModelUID:
            return WriteCFStringProperty(inDataSize, outDataSize, outData, kDevice_ModelUID);
        case kAudioObjectPropertyOwnedObjects:
        case kAudioDevicePropertyStreams: {
            if (inAddress->mScope == kAudioObjectPropertyScopeInput) {
                *outDataSize = 0;
                return kAudioHardwareNoError;
            }
            AudioObjectID streamID = kObjectID_Stream_Output;
            return WritePropertyValue(inDataSize, outDataSize, outData, &streamID, sizeof(streamID));
        }
        case kAudioDevicePropertyRelatedDevices: {
            AudioObjectID devID = kObjectID_Device;
            return WritePropertyValue(inDataSize, outDataSize, outData, &devID, sizeof(devID));
        }
        case kAudioObjectPropertyControlList:
            *outDataSize = 0;
            return kAudioHardwareNoError;
        case kAudioDevicePropertyTransportType: {
            UInt32 val = kAudioDeviceTransportTypeVirtual;
            return WritePropertyValue(inDataSize, outDataSize, outData, &val, sizeof(val));
        }
        case kAudioDevicePropertyClockDomain:
        case kAudioDevicePropertyDeviceCanBeDefaultDevice:
        case kAudioDevicePropertyDeviceCanBeDefaultSystemDevice:
        case kAudioDevicePropertyLatency:
        case kAudioDevicePropertySafetyOffset:
        case kAudioDevicePropertyIsHidden: {
            UInt32 val = 0;
            return WritePropertyValue(inDataSize, outDataSize, outData, &val, sizeof(val));
        }
        case kAudioDevicePropertyDeviceIsAlive: {
            UInt32 val = 1;
            return WritePropertyValue(inDataSize, outDataSize, outData, &val, sizeof(val));
        }
        case kAudioDevicePropertyDeviceIsRunning: {
            pthread_mutex_lock(&gPlugIn_Mutex);
            UInt32 val = (gDevice_IOClientCount > 0) ? 1 : 0;
            pthread_mutex_unlock(&gPlugIn_Mutex);
            return WritePropertyValue(inDataSize, outDataSize, outData, &val, sizeof(val));
        }
        case kAudioDevicePropertyZeroTimeStampPeriod: {
            UInt32 val = kDevice_RingBufferSize;
            return WritePropertyValue(inDataSize, outDataSize, outData, &val, sizeof(val));
        }
        case kAudioDevicePropertyNominalSampleRate: {
            pthread_mutex_lock(&gPlugIn_Mutex);
            Float64 val = gDevice_SampleRate;
            pthread_mutex_unlock(&gPlugIn_Mutex);
            return WritePropertyValue(inDataSize, outDataSize, outData, &val, sizeof(val));
        }
        case kAudioDevicePropertyAvailableNominalSampleRates: {
            AudioValueRange ranges[3];
            for (size_t i = 0; i < 3; ++i) {
                ranges[i].mMinimum = kSupportedSampleRates[i];
                ranges[i].mMaximum = kSupportedSampleRates[i];
            }
            return WritePropertyValue(inDataSize, outDataSize, outData, ranges, sizeof(ranges));
        }
        case kAudioDevicePropertyPreferredChannelsForStereo: {
            if (inAddress->mScope == kAudioObjectPropertyScopeInput) {
                return kAudioHardwareUnknownPropertyError;
            }
            UInt32 channels[2] = {1, 2};
            return WritePropertyValue(inDataSize, outDataSize, outData, channels, sizeof(channels));
        }
        case kAudioDevicePropertyPreferredChannelLayout: {
            if (inAddress->mScope == kAudioObjectPropertyScopeInput) {
                return kAudioHardwareUnknownPropertyError;
            }
            UInt32 needed = (UInt32)offsetof(AudioChannelLayout, mChannelDescriptions);
            if (inDataSize < needed) {
                return kAudioHardwareBadPropertySizeError;
            }
            AudioChannelLayout layout;
            memset(&layout, 0, sizeof(layout));
            layout.mChannelLayoutTag = kAudioChannelLayoutTag_Stereo;
            memcpy(outData, &layout, needed);
            *outDataSize = needed;
            return kAudioHardwareNoError;
        }
        default:
            return kAudioHardwareUnknownPropertyError;
    }
}

static OSStatus Device_SetPropertyData(
    const AudioObjectPropertyAddress* inAddress,
    UInt32 inDataSize,
    const void* inData
) {
    if (inAddress->mSelector != kAudioDevicePropertyNominalSampleRate) {
        return kAudioHardwareUnknownPropertyError;
    }
    if (inDataSize < sizeof(Float64) || inData == NULL) {
        return kAudioHardwareBadPropertySizeError;
    }

    Float64 requestedRate = *((const Float64*)inData);
    if (!IsSupportedSampleRate(requestedRate)) {
        return kAudioDeviceUnsupportedFormatError;
    }

    pthread_mutex_lock(&gPlugIn_Mutex);
    Float64 currentRate = gDevice_SampleRate;
    AudioServerPlugInHostRef host = gPlugIn_Host;
    pthread_mutex_unlock(&gPlugIn_Mutex);

    if (requestedRate == currentRate) {
        return kAudioHardwareNoError;
    }
    if (host == NULL) {
        return kAudioHardwareUnspecifiedError;
    }

    uintptr_t rateInt = (uintptr_t)requestedRate;
    return host->RequestDeviceConfigurationChange(
        host,
        kObjectID_Device,
        kChangeAction_SetSampleRate,
        (void*)rateInt
    );
}

// MARK: - Property Operations: Stream

static Boolean Stream_HasProperty(const AudioObjectPropertyAddress* inAddress) {
    switch (inAddress->mSelector) {
        case kAudioObjectPropertyBaseClass:
        case kAudioObjectPropertyClass:
        case kAudioObjectPropertyOwner:
        case kAudioObjectPropertyOwnedObjects:
        case kAudioStreamPropertyIsActive:
        case kAudioStreamPropertyDirection:
        case kAudioStreamPropertyTerminalType:
        case kAudioStreamPropertyStartingChannel:
        case kAudioStreamPropertyLatency:
        case kAudioStreamPropertyVirtualFormat:
        case kAudioStreamPropertyPhysicalFormat:
        case kAudioStreamPropertyAvailableVirtualFormats:
        case kAudioStreamPropertyAvailablePhysicalFormats:
            return true;
        default:
            return false;
    }
}

static OSStatus Stream_IsPropertySettable(
    const AudioObjectPropertyAddress* inAddress,
    Boolean* outIsSettable
) {
    if (inAddress->mSelector == kAudioStreamPropertyVirtualFormat ||
        inAddress->mSelector == kAudioStreamPropertyPhysicalFormat) {
        *outIsSettable = true;
        return kAudioHardwareNoError;
    }
    if (Stream_HasProperty(inAddress)) {
        *outIsSettable = false;
        return kAudioHardwareNoError;
    }
    return kAudioHardwareUnknownPropertyError;
}

static OSStatus Stream_GetPropertyDataSize(
    const AudioObjectPropertyAddress* inAddress,
    UInt32* outDataSize
) {
    switch (inAddress->mSelector) {
        case kAudioObjectPropertyBaseClass:
        case kAudioObjectPropertyClass:
        case kAudioObjectPropertyOwner:
            *outDataSize = sizeof(AudioClassID);
            return kAudioHardwareNoError;
        case kAudioObjectPropertyOwnedObjects:
            *outDataSize = 0;
            return kAudioHardwareNoError;
        case kAudioStreamPropertyIsActive:
        case kAudioStreamPropertyDirection:
        case kAudioStreamPropertyTerminalType:
        case kAudioStreamPropertyStartingChannel:
        case kAudioStreamPropertyLatency:
            *outDataSize = sizeof(UInt32);
            return kAudioHardwareNoError;
        case kAudioStreamPropertyVirtualFormat:
        case kAudioStreamPropertyPhysicalFormat:
            *outDataSize = sizeof(AudioStreamBasicDescription);
            return kAudioHardwareNoError;
        case kAudioStreamPropertyAvailableVirtualFormats:
        case kAudioStreamPropertyAvailablePhysicalFormats:
            *outDataSize = sizeof(AudioStreamRangedDescription) * 3U;
            return kAudioHardwareNoError;
        default:
            return kAudioHardwareUnknownPropertyError;
    }
}

static OSStatus Stream_GetPropertyData(
    const AudioObjectPropertyAddress* inAddress,
    UInt32 inDataSize,
    UInt32* outDataSize,
    void* outData
) {
    switch (inAddress->mSelector) {
        case kAudioObjectPropertyBaseClass: {
            AudioClassID val = kAudioObjectClassID;
            return WritePropertyValue(inDataSize, outDataSize, outData, &val, sizeof(val));
        }
        case kAudioObjectPropertyClass: {
            AudioClassID val = kAudioStreamClassID;
            return WritePropertyValue(inDataSize, outDataSize, outData, &val, sizeof(val));
        }
        case kAudioObjectPropertyOwner: {
            AudioObjectID val = kObjectID_Device;
            return WritePropertyValue(inDataSize, outDataSize, outData, &val, sizeof(val));
        }
        case kAudioObjectPropertyOwnedObjects:
            *outDataSize = 0;
            return kAudioHardwareNoError;
        case kAudioStreamPropertyIsActive:
        case kAudioStreamPropertyStartingChannel: {
            UInt32 val = 1;
            return WritePropertyValue(inDataSize, outDataSize, outData, &val, sizeof(val));
        }
        case kAudioStreamPropertyDirection:
        case kAudioStreamPropertyLatency: {
            UInt32 val = 0;
            return WritePropertyValue(inDataSize, outDataSize, outData, &val, sizeof(val));
        }
        case kAudioStreamPropertyTerminalType: {
            UInt32 val = kAudioStreamTerminalTypeSpeaker;
            return WritePropertyValue(inDataSize, outDataSize, outData, &val, sizeof(val));
        }
        case kAudioStreamPropertyVirtualFormat:
        case kAudioStreamPropertyPhysicalFormat: {
            AudioStreamBasicDescription desc;
            pthread_mutex_lock(&gPlugIn_Mutex);
            Float64 rate = gDevice_SampleRate;
            pthread_mutex_unlock(&gPlugIn_Mutex);
            FillStreamDescription(&desc, rate);
            return WritePropertyValue(inDataSize, outDataSize, outData, &desc, sizeof(desc));
        }
        case kAudioStreamPropertyAvailableVirtualFormats:
        case kAudioStreamPropertyAvailablePhysicalFormats: {
            AudioStreamRangedDescription descs[3];
            for (size_t i = 0; i < 3; ++i) {
                FillStreamDescription(&descs[i].mFormat, kSupportedSampleRates[i]);
                descs[i].mSampleRateRange.mMinimum = kSupportedSampleRates[i];
                descs[i].mSampleRateRange.mMaximum = kSupportedSampleRates[i];
            }
            return WritePropertyValue(inDataSize, outDataSize, outData, descs, sizeof(descs));
        }
        default:
            return kAudioHardwareUnknownPropertyError;
    }
}

static OSStatus Stream_SetPropertyData(
    const AudioObjectPropertyAddress* inAddress,
    UInt32 inDataSize,
    const void* inData
) {
    if (inAddress->mSelector != kAudioStreamPropertyVirtualFormat &&
        inAddress->mSelector != kAudioStreamPropertyPhysicalFormat) {
        return kAudioHardwareUnknownPropertyError;
    }
    if (inDataSize < sizeof(AudioStreamBasicDescription) || inData == NULL) {
        return kAudioHardwareBadPropertySizeError;
    }

    const AudioStreamBasicDescription* newFmt = (const AudioStreamBasicDescription*)inData;
    if (newFmt->mFormatID != kAudioFormatLinearPCM ||
        newFmt->mChannelsPerFrame != kDevice_NumChannels ||
        newFmt->mBitsPerChannel != kDevice_BitsPerChannel ||
        (newFmt->mFormatFlags & kAudioFormatFlagIsFloat) == 0 ||
        !IsSupportedSampleRate(newFmt->mSampleRate)) {
        return kAudioDeviceUnsupportedFormatError;
    }

    pthread_mutex_lock(&gPlugIn_Mutex);
    Float64 currentRate = gDevice_SampleRate;
    AudioServerPlugInHostRef host = gPlugIn_Host;
    pthread_mutex_unlock(&gPlugIn_Mutex);

    if (newFmt->mSampleRate == currentRate) {
        return kAudioHardwareNoError;
    }
    if (host == NULL) {
        return kAudioHardwareUnspecifiedError;
    }

    uintptr_t rateInt = (uintptr_t)newFmt->mSampleRate;
    return host->RequestDeviceConfigurationChange(
        host,
        kObjectID_Device,
        kChangeAction_SetSampleRate,
        (void*)rateInt
    );
}

// MARK: - Property Dispatchers

static Boolean STDMETHODCALLTYPE Sink_HasProperty(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inObjectID,
    pid_t inClientProcessID,
    const AudioObjectPropertyAddress* inAddress
) {
    (void)inDriver;
    (void)inClientProcessID;
    if (inAddress == NULL) {
        return false;
    }

    switch (inObjectID) {
        case kObjectID_PlugIn:
            return PlugIn_HasProperty(inAddress);
        case kObjectID_Device:
            return Device_HasProperty(inAddress);
        case kObjectID_Stream_Output:
            return Stream_HasProperty(inAddress);
        default:
            return false;
    }
}

static OSStatus STDMETHODCALLTYPE Sink_IsPropertySettable(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inObjectID,
    pid_t inClientProcessID,
    const AudioObjectPropertyAddress* inAddress,
    Boolean* outIsSettable
) {
    (void)inDriver;
    (void)inClientProcessID;
    if (inAddress == NULL || outIsSettable == NULL) {
        return kAudioHardwareIllegalOperationError;
    }

    switch (inObjectID) {
        case kObjectID_PlugIn:
            if (!PlugIn_HasProperty(inAddress)) {
                return kAudioHardwareUnknownPropertyError;
            }
            *outIsSettable = false;
            return kAudioHardwareNoError;
        case kObjectID_Device:
            return Device_IsPropertySettable(inAddress, outIsSettable);
        case kObjectID_Stream_Output:
            return Stream_IsPropertySettable(inAddress, outIsSettable);
        default:
            return kAudioHardwareBadObjectError;
    }
}

static OSStatus STDMETHODCALLTYPE Sink_GetPropertyDataSize(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inObjectID,
    pid_t inClientProcessID,
    const AudioObjectPropertyAddress* inAddress,
    UInt32 inQualifierDataSize,
    const void* inQualifierData,
    UInt32* outDataSize
) {
    (void)inDriver;
    (void)inClientProcessID;
    (void)inQualifierDataSize;
    (void)inQualifierData;
    if (inAddress == NULL || outDataSize == NULL) {
        return kAudioHardwareIllegalOperationError;
    }

    switch (inObjectID) {
        case kObjectID_PlugIn:
            return PlugIn_GetPropertyDataSize(inAddress, outDataSize);
        case kObjectID_Device:
            return Device_GetPropertyDataSize(inAddress, outDataSize);
        case kObjectID_Stream_Output:
            return Stream_GetPropertyDataSize(inAddress, outDataSize);
        default:
            return kAudioHardwareBadObjectError;
    }
}

static OSStatus STDMETHODCALLTYPE Sink_GetPropertyData(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inObjectID,
    pid_t inClientProcessID,
    const AudioObjectPropertyAddress* inAddress,
    UInt32 inQualifierDataSize,
    const void* inQualifierData,
    UInt32 inDataSize,
    UInt32* outDataSize,
    void* outData
) {
    (void)inDriver;
    (void)inClientProcessID;
    if (inAddress == NULL || outDataSize == NULL || outData == NULL) {
        return kAudioHardwareIllegalOperationError;
    }

    switch (inObjectID) {
        case kObjectID_PlugIn:
            return PlugIn_GetPropertyData(inAddress, inQualifierDataSize, inQualifierData, inDataSize, outDataSize, outData);
        case kObjectID_Device:
            return Device_GetPropertyData(inAddress, inDataSize, outDataSize, outData);
        case kObjectID_Stream_Output:
            return Stream_GetPropertyData(inAddress, inDataSize, outDataSize, outData);
        default:
            return kAudioHardwareBadObjectError;
    }
}

static OSStatus STDMETHODCALLTYPE Sink_SetPropertyData(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inObjectID,
    pid_t inClientProcessID,
    const AudioObjectPropertyAddress* inAddress,
    UInt32 inQualifierDataSize,
    const void* inQualifierData,
    UInt32 inDataSize,
    const void* inData
) {
    (void)inDriver;
    (void)inClientProcessID;
    (void)inQualifierDataSize;
    (void)inQualifierData;
    if (inAddress == NULL) {
        return kAudioHardwareIllegalOperationError;
    }

    switch (inObjectID) {
        case kObjectID_PlugIn:
            return PlugIn_HasProperty(inAddress) ? kAudioHardwareUnsupportedOperationError : kAudioHardwareUnknownPropertyError;
        case kObjectID_Device:
            return Device_SetPropertyData(inAddress, inDataSize, inData);
        case kObjectID_Stream_Output:
            return Stream_SetPropertyData(inAddress, inDataSize, inData);
        default:
            return kAudioHardwareBadObjectError;
    }
}

// MARK: - IO Operations

static OSStatus STDMETHODCALLTYPE Sink_StartIO(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inDeviceObjectID,
    UInt32 inClientID
) {
    (void)inDriver;
    (void)inClientID;
    if (inDeviceObjectID != kObjectID_Device) {
        return kAudioHardwareBadObjectError;
    }

    pthread_mutex_lock(&gPlugIn_Mutex);
    if (gDevice_IOClientCount == 0) {
        UpdateHostTicksPerFrameLocked();
        gDevice_AnchorHostTime = mach_absolute_time();
    }
    ++gDevice_IOClientCount;
    pthread_mutex_unlock(&gPlugIn_Mutex);
    return kAudioHardwareNoError;
}

static OSStatus STDMETHODCALLTYPE Sink_StopIO(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inDeviceObjectID,
    UInt32 inClientID
) {
    (void)inDriver;
    (void)inClientID;
    if (inDeviceObjectID != kObjectID_Device) {
        return kAudioHardwareBadObjectError;
    }

    pthread_mutex_lock(&gPlugIn_Mutex);
    if (gDevice_IOClientCount > 0) {
        --gDevice_IOClientCount;
    }
    pthread_mutex_unlock(&gPlugIn_Mutex);
    return kAudioHardwareNoError;
}

static OSStatus STDMETHODCALLTYPE Sink_GetZeroTimeStamp(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inDeviceObjectID,
    UInt32 inClientID,
    Float64* outSampleTime,
    UInt64* outHostTime,
    UInt64* outSeed
) {
    (void)inDriver;
    (void)inClientID;
    if (inDeviceObjectID != kObjectID_Device) {
        return kAudioHardwareBadObjectError;
    }
    if (outSampleTime == NULL || outHostTime == NULL || outSeed == NULL) {
        return kAudioHardwareIllegalOperationError;
    }

    pthread_mutex_lock(&gPlugIn_Mutex);
    Float64 hostTicksPerFrame = gDevice_HostTicksPerFrame;
    UInt64 anchorHostTime = gDevice_AnchorHostTime;
    UInt64 seed = gDevice_ClockSeed;
    pthread_mutex_unlock(&gPlugIn_Mutex);

    UInt64 currentHostTime = mach_absolute_time();
    Float64 hostTicksPerRing = hostTicksPerFrame * (Float64)kDevice_RingBufferSize;
    UInt64 cycleCount = 0;
    if (currentHostTime > anchorHostTime && hostTicksPerRing > 0.0) {
        cycleCount = (UInt64)(((Float64)(currentHostTime - anchorHostTime)) / hostTicksPerRing);
    }

    *outSampleTime = (Float64)cycleCount * (Float64)kDevice_RingBufferSize;
    *outHostTime = anchorHostTime + (UInt64)((Float64)cycleCount * hostTicksPerRing);
    *outSeed = seed;
    return kAudioHardwareNoError;
}

static OSStatus STDMETHODCALLTYPE Sink_WillDoIOOperation(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inDeviceObjectID,
    UInt32 inClientID,
    UInt32 inOperationID,
    Boolean* outWillDo,
    Boolean* outWillDoInPlace
) {
    (void)inDriver;
    (void)inClientID;
    if (inDeviceObjectID != kObjectID_Device) {
        return kAudioHardwareBadObjectError;
    }
    if (outWillDo == NULL || outWillDoInPlace == NULL) {
        return kAudioHardwareIllegalOperationError;
    }

    if (inOperationID == kAudioServerPlugInIOOperationWriteMix) {
        *outWillDo = true;
        *outWillDoInPlace = true;
    } else {
        *outWillDo = false;
        *outWillDoInPlace = true;
    }
    return kAudioHardwareNoError;
}

static OSStatus STDMETHODCALLTYPE Sink_BeginIOOperation(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inDeviceObjectID,
    UInt32 inClientID,
    UInt32 inOperationID,
    UInt32 inIOBufferFrameSize,
    const AudioServerPlugInIOCycleInfo* inIOCycleInfo
) {
    (void)inDriver;
    (void)inDeviceObjectID;
    (void)inClientID;
    (void)inOperationID;
    (void)inIOBufferFrameSize;
    (void)inIOCycleInfo;
    return kAudioHardwareNoError;
}

static OSStatus STDMETHODCALLTYPE Sink_DoIOOperation(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inDeviceObjectID,
    AudioObjectID inStreamObjectID,
    UInt32 inClientID,
    UInt32 inOperationID,
    UInt32 inIOBufferFrameSize,
    const AudioServerPlugInIOCycleInfo* inIOCycleInfo,
    void* ioMainBuffer,
    void* ioSecondaryBuffer
) {
    (void)inDriver;
    (void)inDeviceObjectID;
    (void)inStreamObjectID;
    (void)inClientID;
    (void)inOperationID;
    (void)inIOBufferFrameSize;
    (void)inIOCycleInfo;
    (void)ioMainBuffer;
    (void)ioSecondaryBuffer;
    return kAudioHardwareNoError;
}

static OSStatus STDMETHODCALLTYPE Sink_EndIOOperation(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inDeviceObjectID,
    UInt32 inClientID,
    UInt32 inOperationID,
    UInt32 inIOBufferFrameSize,
    const AudioServerPlugInIOCycleInfo* inIOCycleInfo
) {
    (void)inDriver;
    (void)inDeviceObjectID;
    (void)inClientID;
    (void)inOperationID;
    (void)inIOBufferFrameSize;
    (void)inIOCycleInfo;
    return kAudioHardwareNoError;
}

// MARK: - VTable & Factory

static AudioServerPlugInDriverInterface gAudioServerPlugInDriverInterface = {
    NULL,
    Sink_QueryInterface,
    Sink_AddRef,
    Sink_Release,
    Sink_Initialize,
    Sink_CreateDevice,
    Sink_DestroyDevice,
    Sink_AddDeviceClient,
    Sink_RemoveDeviceClient,
    Sink_PerformDeviceConfigurationChange,
    Sink_AbortDeviceConfigurationChange,
    Sink_HasProperty,
    Sink_IsPropertySettable,
    Sink_GetPropertyDataSize,
    Sink_GetPropertyData,
    Sink_SetPropertyData,
    Sink_StartIO,
    Sink_StopIO,
    Sink_GetZeroTimeStamp,
    Sink_WillDoIOOperation,
    Sink_BeginIOOperation,
    Sink_DoIOOperation,
    Sink_EndIOOperation
};

__attribute__((visibility("default")))
void* CaptureViewerSink_Create(CFAllocatorRef inAllocator, CFUUIDRef inRequestedTypeUUID) {
    (void)inAllocator;
    if (inRequestedTypeUUID != NULL && CFEqual(inRequestedTypeUUID, kAudioServerPlugInTypeUUID)) {
        pthread_mutex_lock(&gPlugIn_Mutex);
        ++gPlugIn_RefCount;
        pthread_mutex_unlock(&gPlugIn_Mutex);
        return &gAudioServerPlugInDriverInterfacePtr;
    }
    return NULL;
}
