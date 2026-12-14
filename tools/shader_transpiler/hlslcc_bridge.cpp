#include "hlslcc.h"
#include <cstdlib>
#include <cstring>
#include <sstream>
#include <string>
#include <vector>

struct ReflectedMember {
    std::string cbName;
    std::string name;
    int cType;
    int rows;
    int cols;
    int isMatrix;
    int arraySize;
    int isUsed;
    uint32_t metalOffset;
};

struct ReflectedStruct {
    std::string name;
    uint32_t metalOffset;
    int arraySize;
    uint32_t structSize;
    std::vector<ReflectedMember> members;
};

struct ReflectedCB {
    std::string name;
    int bindIndex;
    uint32_t metalSize;
    std::vector<ReflectedMember> members;
    std::vector<ReflectedStruct> structs;
};

struct ReflectedTexture {
    std::string name;
    int bindIndex;
    int samplerIndex;
    int multisampled;
    int dim;
    int isUAV;
};

struct ReflectedBuffer {
    std::string name;
    int bindIndex;
    int isUAV;
};

static uint32_t AlignUp(uint32_t v, uint32_t align) {
    return (v + align - 1) & ~(align - 1);
}

static void GetMetalTypeSizeAlign(int cType, int rows, int cols, int isMatrix, int arraySize, uint32_t& outSize, uint32_t& outAlign) {
    bool isHalf = (cType == SVT_FLOAT16 || cType == SVT_FLOAT10 || cType == SVT_INT16 || cType == SVT_INT12 || cType == SVT_UINT16 || cType == SVT_UINT8);
    uint32_t scalarSize = isHalf ? 2 : 4;
    if (isMatrix) {
        uint32_t vecAlign = isHalf ? 8 : 16;
        uint32_t vecSize = isHalf ? 8 : 16;
        uint32_t vecCount = (uint32_t)(cols > 0 ? cols : 4);
        uint32_t count = vecCount * (uint32_t)(arraySize > 1 ? arraySize : 1);
        outAlign = vecAlign;
        outSize = vecSize * count;
        return;
    }
    int n = cols > 0 ? cols : 1;
    uint32_t elemAlign = (n == 1) ? scalarSize : (n == 2 ? scalarSize * 2 : scalarSize * 4);
    uint32_t elemSize = (n == 1) ? scalarSize : (n == 2 ? scalarSize * 2 : scalarSize * 4);
    outAlign = elemAlign;
    uint32_t count = (uint32_t)(arraySize > 1 ? arraySize : 1);
    outSize = AlignUp(elemSize, elemAlign) * count;
}

class BridgeReflection : public HLSLccReflection {
public:
    std::vector<ReflectedCB> cbs;
    std::vector<ReflectedTexture> textures;
    std::vector<ReflectedBuffer> buffers;
    std::vector<std::string> errors;
    // Pending struct members for current CB
    std::vector<ReflectedMember> pendingStructMembers;

    void OnDiagnostics(const std::string& error, int line, bool isError) override {
        if (isError) {
            std::ostringstream oss;
            oss << "line " << line << ": " << error;
            errors.push_back(oss.str());
        }
    }

    bool OnConstantBuffer(const std::string& name, size_t bufferSize, size_t memberCount) override {
        if (memberCount == 0) return false;
        ReflectedCB cb;
        cb.name = name;
        cb.bindIndex = -1;
        cb.metalSize = 0;
        cbs.push_back(cb);
        pendingStructMembers.clear();
        return true;
    }

    bool OnConstant(const std::string& name, int bindIndex, SHADER_VARIABLE_TYPE cType, int rows, int cols, bool isMatrix, int arraySize, bool isUsed) override {
        if (!isUsed) return false;
        if (cbs.empty()) return true;

        size_t dotPos = name.find("[].");
        if (dotPos != std::string::npos) {
            ReflectedMember m;
            m.cbName = name.substr(0, dotPos);
            m.name = name.substr(dotPos + 3);
            m.cType = (int)cType;
            m.rows = rows;
            m.cols = cols;
            m.isMatrix = isMatrix ? 1 : 0;
            m.arraySize = arraySize;
            m.isUsed = 1;
            m.metalOffset = 0;
            pendingStructMembers.push_back(m);
            return true;
        }

        if (cType == SVT_VOID) {
            // Top-level struct array reported after its members
            ReflectedStruct st;
            st.name = name;
            st.metalOffset = 0;
            st.arraySize = arraySize;
            st.structSize = 0;
            for (const auto& sm : pendingStructMembers) {
                if (sm.cbName == name) {
                    st.members.push_back(sm);
                }
            }
            cbs.back().structs.push_back(st);
            return true;
        }

        ReflectedMember m;
        m.cbName = cbs.back().name;
        m.name = name;
        m.cType = (int)cType;
        m.rows = rows;
        m.cols = cols;
        m.isMatrix = isMatrix ? 1 : 0;
        m.arraySize = arraySize;
        m.isUsed = 1;
        m.metalOffset = 0;
        cbs.back().members.push_back(m);
        return true;
    }

    void OnConstantBufferBinding(const std::string& name, int bindIndex) override {
        for (auto& cb : cbs) {
            if (cb.name == name) {
                cb.bindIndex = bindIndex;
            }
        }
    }

    void OnTextureBinding(const std::string& name, int bindIndex, int samplerIndex, bool multisampled, HLSLCC_TEX_DIMENSION dim, bool isUAV) override {
        ReflectedTexture t;
        t.name = name;
        t.bindIndex = bindIndex;
        t.samplerIndex = samplerIndex;
        t.multisampled = multisampled ? 1 : 0;
        t.dim = (int)dim;
        t.isUAV = isUAV ? 1 : 0;
        textures.push_back(t);
    }

    void OnBufferBinding(const std::string& name, int bindIndex, bool isUAV) override {
        ReflectedBuffer b;
        b.name = name;
        b.bindIndex = bindIndex;
        b.isUAV = isUAV ? 1 : 0;
        buffers.push_back(b);
    }
};

static std::string EscapeJson(const std::string& s) {
    std::string out;
    out.reserve(s.size() + 8);
    for (char c : s) {
        switch (c) {
            case '"': out += "\\\""; break;
            case '\\': out += "\\\\"; break;
            case '\n': out += "\\n"; break;
            case '\r': out += "\\r"; break;
            case '\t': out += "\\t"; break;
            default:
                if ((unsigned char)c < 0x20) {
                    char buf[8];
                    snprintf(buf, sizeof(buf), "\\u%04x", (unsigned char)c);
                    out += buf;
                } else {
                    out += c;
                }
        }
    }
    return out;
}

extern "C" {

int hlslcc_translate_dxbc_to_metal(
    const uint8_t* dxbcBytes,
    uint32_t dxbcLen,
    uint32_t flags,
    char** outSource,
    char** outReflectionJson,
    char** outError
) {
    *outSource = nullptr;
    *outReflectionJson = nullptr;
    *outError = nullptr;

    if (!dxbcBytes || dxbcLen < 32) {
        *outError = strdup("Invalid DXBC buffer");
        return 0;
    }

    std::vector<uint8_t> buf(dxbcBytes, dxbcBytes + dxbcLen);
    HLSLccSamplerPrecisionInfo samplerPrecisions;
    BridgeReflection reflection;
    GLSLShader result;

    int ok = TranslateHLSLFromMem(
        reinterpret_cast<const char*>(buf.data()),
        flags,
        LANG_METAL,
        nullptr,
        nullptr,
        samplerPrecisions,
        reflection,
        &result
    );

    if (!ok || result.sourceCode.empty()) {
        std::ostringstream err;
        err << "TranslateHLSLFromMem failed";
        for (const auto& e : reflection.errors) {
            err << "; " << e;
        }
        *outError = strdup(err.str().c_str());
        return 0;
    }

    // Recompute Metal struct member offsets & total CB sizes
    for (auto& cb : reflection.cbs) {
        uint32_t off = 0;
        uint32_t maxAlign = 1;
        for (auto& st : cb.structs) {
            uint32_t soff = 0;
            uint32_t smaxAlign = 1;
            for (auto& sm : st.members) {
                uint32_t sz = 0, al = 4;
                GetMetalTypeSizeAlign(sm.cType, sm.rows, sm.cols, sm.isMatrix, sm.arraySize, sz, al);
                soff = AlignUp(soff, al);
                sm.metalOffset = soff;
                soff += sz;
                if (al > smaxAlign) smaxAlign = al;
            }
            st.structSize = AlignUp(soff, smaxAlign);
            off = AlignUp(off, smaxAlign);
            st.metalOffset = off;
            off += st.structSize * (uint32_t)(st.arraySize > 1 ? st.arraySize : 1);
            if (smaxAlign > maxAlign) maxAlign = smaxAlign;
        }
        for (auto& m : cb.members) {
            uint32_t sz = 0, al = 4;
            GetMetalTypeSizeAlign(m.cType, m.rows, m.cols, m.isMatrix, m.arraySize, sz, al);
            off = AlignUp(off, al);
            m.metalOffset = off;
            off += sz;
            if (al > maxAlign) maxAlign = al;
        }
        cb.metalSize = AlignUp(off, maxAlign);
        if (cb.metalSize == 0) cb.metalSize = 4;
    }

    std::ostringstream js;
    js << "{";
    js << "\"shaderType\":" << result.shaderType << ",";
    js << "\"cbs\":[";
    bool firstCb = true;
    for (const auto& cb : reflection.cbs) {
        if ((cb.members.empty() && cb.structs.empty()) || cb.bindIndex < 0) continue;
        if (!firstCb) js << ",";
        firstCb = false;
        js << "{\"name\":\"" << EscapeJson(cb.name) << "\",\"bind\":" << cb.bindIndex << ",\"size\":" << cb.metalSize << ",\"members\":[";
        for (size_t i = 0; i < cb.members.size(); ++i) {
            const auto& m = cb.members[i];
            if (i > 0) js << ",";
            js << "{\"name\":\"" << EscapeJson(m.name) << "\",\"cType\":" << m.cType
               << ",\"rows\":" << m.rows << ",\"cols\":" << m.cols
               << ",\"isMatrix\":" << m.isMatrix << ",\"arraySize\":" << m.arraySize
               << ",\"offset\":" << m.metalOffset << "}";
        }
        js << "],\"structs\":[";
        for (size_t i = 0; i < cb.structs.size(); ++i) {
            const auto& st = cb.structs[i];
            if (i > 0) js << ",";
            js << "{\"name\":\"" << EscapeJson(st.name) << "\",\"offset\":" << st.metalOffset
               << ",\"arraySize\":" << st.arraySize << ",\"structSize\":" << st.structSize << ",\"members\":[";
            for (size_t j = 0; j < st.members.size(); ++j) {
                const auto& m = st.members[j];
                if (j > 0) js << ",";
                js << "{\"name\":\"" << EscapeJson(m.name) << "\",\"cType\":" << m.cType
                   << ",\"rows\":" << m.rows << ",\"cols\":" << m.cols
                   << ",\"isMatrix\":" << m.isMatrix << ",\"arraySize\":" << m.arraySize
                   << ",\"offset\":" << m.metalOffset << "}";
            }
            js << "]}";
        }
        js << "]}";
    }
    js << "],\"textures\":[";
    for (size_t i = 0; i < reflection.textures.size(); ++i) {
        const auto& t = reflection.textures[i];
        if (i > 0) js << ",";
        js << "{\"name\":\"" << EscapeJson(t.name) << "\",\"bind\":" << t.bindIndex
           << ",\"sampler\":" << t.samplerIndex << ",\"ms\":" << t.multisampled
           << ",\"dim\":" << t.dim << ",\"uav\":" << t.isUAV << "}";
    }
    js << "],\"buffers\":[";
    for (size_t i = 0; i < reflection.buffers.size(); ++i) {
        const auto& b = reflection.buffers[i];
        if (i > 0) js << ",";
        js << "{\"name\":\"" << EscapeJson(b.name) << "\",\"bind\":" << b.bindIndex << ",\"uav\":" << b.isUAV << "}";
    }
    js << "]}";

    *outSource = strdup(result.sourceCode.c_str());
    *outReflectionJson = strdup(js.str().c_str());
    return 1;
}

void hlslcc_free_string(char* p) {
    free(p);
}

} // extern "C"
