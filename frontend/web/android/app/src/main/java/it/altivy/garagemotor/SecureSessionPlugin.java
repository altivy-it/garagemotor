package it.altivy.garagemotor;

import android.content.Context;
import android.content.SharedPreferences;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.util.Base64;
import com.getcapacitor.JSObject;
import com.getcapacitor.Plugin;
import com.getcapacitor.PluginCall;
import com.getcapacitor.PluginMethod;
import com.getcapacitor.annotation.CapacitorPlugin;
import java.nio.charset.StandardCharsets;
import java.security.GeneralSecurityException;
import java.security.KeyStore;
import java.util.regex.Pattern;
import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

/**
 * Guarda segredos da sessão (o bearer opaco da instância) cifrados com uma chave AES-256-GCM do
 * Android Keystore, que nunca sai do aparelho. Só o texto cifrado fica nas preferências privadas,
 * fora de backup (data_extraction_rules). Nada aqui é registrado em log.
 *
 * Plugin local, sem dependência de terceiros (plano: "Keystore/APIs da plataforma, não
 * localStorage ou plugin não auditado"). O consumo pelo front-end fica com a T066.
 */
@CapacitorPlugin(name = "SecureSession")
public class SecureSessionPlugin extends Plugin {

    private static final String KEYSTORE = "AndroidKeyStore";
    private static final String KEY_ALIAS = "it.altivy.garagemotor.session.v1";
    private static final String PREFERENCES = "it.altivy.garagemotor.session";
    private static final String TRANSFORMATION = "AES/GCM/NoPadding";
    private static final int TAG_BITS = 128;
    private static final int MAX_VALUE_LENGTH = 8192;
    private static final Pattern NAME = Pattern.compile("^[a-z0-9._-]{1,64}$");

    @PluginMethod
    public void set(PluginCall call) {
        String name = call.getString("name");
        String value = call.getString("value");
        if (!validName(name) || value == null || value.isEmpty() || value.length() > MAX_VALUE_LENGTH) {
            call.reject("Parâmetros inválidos.", "INVALID_ARGUMENT");
            return;
        }
        try {
            Cipher cipher = Cipher.getInstance(TRANSFORMATION);
            cipher.init(Cipher.ENCRYPT_MODE, key());
            byte[] sealed = cipher.doFinal(value.getBytes(StandardCharsets.UTF_8));
            String stored = encode(cipher.getIV()) + ":" + encode(sealed);
            if (!preferences().edit().putString(name, stored).commit()) {
                call.reject("Falha ao gravar.", "STORAGE_FAILED");
                return;
            }
            call.resolve();
        } catch (GeneralSecurityException | RuntimeException e) {
            call.reject("Falha ao proteger o valor.", "KEYSTORE_FAILED");
        }
    }

    @PluginMethod
    public void get(PluginCall call) {
        String name = call.getString("name");
        if (!validName(name)) {
            call.reject("Parâmetros inválidos.", "INVALID_ARGUMENT");
            return;
        }
        JSObject result = new JSObject();
        String stored = preferences().getString(name, null);
        if (stored == null) {
            result.put("value", JSObject.NULL);
            call.resolve(result);
            return;
        }
        try {
            String[] parts = stored.split(":", 2);
            if (parts.length != 2) throw new GeneralSecurityException("formato");
            Cipher cipher = Cipher.getInstance(TRANSFORMATION);
            cipher.init(Cipher.DECRYPT_MODE, key(), new GCMParameterSpec(TAG_BITS, decode(parts[0])));
            result.put("value", new String(cipher.doFinal(decode(parts[1])), StandardCharsets.UTF_8));
        } catch (GeneralSecurityException | RuntimeException e) {
            // Chave invalidada ou valor adulterado: descarta e exige novo login, sem sucesso falso.
            preferences().edit().remove(name).commit();
            result.put("value", JSObject.NULL);
        }
        call.resolve(result);
    }

    @PluginMethod
    public void remove(PluginCall call) {
        String name = call.getString("name");
        if (!validName(name)) {
            call.reject("Parâmetros inválidos.", "INVALID_ARGUMENT");
            return;
        }
        preferences().edit().remove(name).commit();
        call.resolve();
    }

    /** Troca de instância ou saída: apaga todos os valores e a própria chave do Keystore. */
    @PluginMethod
    public void clear(PluginCall call) {
        preferences().edit().clear().commit();
        try {
            KeyStore store = KeyStore.getInstance(KEYSTORE);
            store.load(null);
            if (store.containsAlias(KEY_ALIAS)) store.deleteEntry(KEY_ALIAS);
        } catch (GeneralSecurityException | java.io.IOException e) {
            call.reject("Falha ao remover a chave.", "KEYSTORE_FAILED");
            return;
        }
        call.resolve();
    }

    private SharedPreferences preferences() {
        return getContext().getSharedPreferences(PREFERENCES, Context.MODE_PRIVATE);
    }

    private static boolean validName(String name) {
        return name != null && NAME.matcher(name).matches();
    }

    private static SecretKey key() throws GeneralSecurityException {
        try {
            KeyStore store = KeyStore.getInstance(KEYSTORE);
            store.load(null);
            KeyStore.Entry entry = store.getEntry(KEY_ALIAS, null);
            if (entry instanceof KeyStore.SecretKeyEntry) {
                return ((KeyStore.SecretKeyEntry) entry).getSecretKey();
            }
        } catch (java.io.IOException e) {
            throw new GeneralSecurityException(e);
        }
        KeyGenerator generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, KEYSTORE);
        generator.init(new KeyGenParameterSpec.Builder(
                KEY_ALIAS, KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
            .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
            .setKeySize(256)
            .setRandomizedEncryptionRequired(true)
            .build());
        return generator.generateKey();
    }

    private static String encode(byte[] bytes) {
        return Base64.encodeToString(bytes, Base64.NO_WRAP);
    }

    private static byte[] decode(String text) {
        return Base64.decode(text, Base64.NO_WRAP);
    }
}
