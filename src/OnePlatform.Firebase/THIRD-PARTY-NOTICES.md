# Third-party notices

`RecursiveAI.OnePlatform.Firebase` contains no third-party code. When an app builds, its targets fetch the libraries below, by exact version
and SHA-256, from Google's Maven repository (`https://dl.google.com/dl/android/maven2`) or Maven Central, and add them to the app's APK. The package
does not redistribute them; the app that ships them follows each library's licence.

- **Apache License 2.0** (https://www.apache.org/licenses/LICENSE-2.0): Firebase Messaging and the other Firebase libraries, AndroidX, Google's data-transport,
  Kotlin and kotlinx, Okio, JetBrains annotations, error-prone annotations, Guava's `listenablefuture`, `javax.inject`.
- **BSD-3-Clause**: `androidx.datastore:datastore-preferences-external-protobuf` (Protocol Buffers).
- **Android Software Development Kit License** (https://developer.android.com/studio/terms): Google Play services libraries (`play-services-*`) and
  two Firebase interop libraries. This licence is why the libraries are fetched at build time instead of being packed here.

Firebase Messaging 26.0.3 is the library the app asks for; the rest are what its published dependency list resolves to.

| Library | Version | Licence |
|---|---|---|
| `androidx.activity:activity` | 1.0.0 | Apache-2.0 |
| `androidx.annotation:annotation-experimental` | 1.3.0 | Apache-2.0 |
| `androidx.annotation:annotation-jvm` | 1.8.1 | Apache-2.0 |
| `androidx.arch.core:core-common` | 2.1.0 | Apache-2.0 |
| `androidx.arch.core:core-runtime` | 2.1.0 | Apache-2.0 |
| `androidx.collection:collection` | 1.1.0 | Apache-2.0 |
| `androidx.concurrent:concurrent-futures` | 1.1.0 | Apache-2.0 |
| `androidx.core:core` | 1.9.0 | Apache-2.0 |
| `androidx.customview:customview` | 1.0.0 | Apache-2.0 |
| `androidx.datastore:datastore-android` | 1.1.7 | Apache-2.0 |
| `androidx.datastore:datastore-core-android` | 1.1.7 | Apache-2.0 |
| `androidx.datastore:datastore-core-okio` | 1.1.7 | Apache-2.0 |
| `androidx.datastore:datastore-core-okio-jvm` | 1.1.7 | Apache-2.0 |
| `androidx.datastore:datastore-preferences-android` | 1.1.7 | Apache-2.0 |
| `androidx.datastore:datastore-preferences-core` | 1.1.7 | Apache-2.0 |
| `androidx.datastore:datastore-preferences-external-protobuf` | 1.1.7 | BSD-3-Clause |
| `androidx.datastore:datastore-preferences-proto` | 1.1.7 | Apache-2.0 |
| `androidx.documentfile:documentfile` | 1.0.0 | Apache-2.0 |
| `androidx.fragment:fragment` | 1.1.0 | Apache-2.0 |
| `androidx.legacy:legacy-support-core-utils` | 1.0.0 | Apache-2.0 |
| `androidx.lifecycle:lifecycle-common` | 2.3.1 | Apache-2.0 |
| `androidx.lifecycle:lifecycle-livedata` | 2.0.0 | Apache-2.0 |
| `androidx.lifecycle:lifecycle-livedata-core` | 2.0.0 | Apache-2.0 |
| `androidx.lifecycle:lifecycle-runtime` | 2.3.1 | Apache-2.0 |
| `androidx.lifecycle:lifecycle-viewmodel` | 2.1.0 | Apache-2.0 |
| `androidx.loader:loader` | 1.0.0 | Apache-2.0 |
| `androidx.localbroadcastmanager:localbroadcastmanager` | 1.0.0 | Apache-2.0 |
| `androidx.print:print` | 1.0.0 | Apache-2.0 |
| `androidx.savedstate:savedstate` | 1.0.0 | Apache-2.0 |
| `androidx.versionedparcelable:versionedparcelable` | 1.1.1 | Apache-2.0 |
| `androidx.viewpager:viewpager` | 1.0.0 | Apache-2.0 |
| `com.google.android.datatransport:transport-api` | 5.0.0 | Apache-2.0 |
| `com.google.android.datatransport:transport-backend-cct` | 5.0.0 | Apache-2.0 |
| `com.google.android.datatransport:transport-runtime` | 5.0.0 | Apache-2.0 |
| `com.google.android.gms:play-services-base` | 18.9.0 | Android-SDK-License |
| `com.google.android.gms:play-services-basement` | 18.10.0 | Android-SDK-License |
| `com.google.android.gms:play-services-cloud-messaging` | 17.4.0 | Android-SDK-License |
| `com.google.android.gms:play-services-stats` | 17.0.2 | Android-SDK-License |
| `com.google.android.gms:play-services-tasks` | 18.4.1 | Android-SDK-License |
| `com.google.errorprone:error_prone_annotations` | 2.26.0 | Apache-2.0 |
| `com.google.firebase:firebase-annotations` | 18.0.0 | Apache-2.0 |
| `com.google.firebase:firebase-common` | 23.0.0 | Apache-2.0 |
| `com.google.firebase:firebase-components` | 20.0.0 | Apache-2.0 |
| `com.google.firebase:firebase-datatransport` | 21.0.0 | Apache-2.0 |
| `com.google.firebase:firebase-encoders` | 18.0.0 | Apache-2.0 |
| `com.google.firebase:firebase-encoders-json` | 19.0.0 | Apache-2.0 |
| `com.google.firebase:firebase-encoders-proto` | 17.0.0 | Apache-2.0 |
| `com.google.firebase:firebase-iid-interop` | 17.1.0 | Android-SDK-License |
| `com.google.firebase:firebase-installations` | 20.0.0 | Apache-2.0 |
| `com.google.firebase:firebase-installations-interop` | 18.0.0 | Apache-2.0 |
| `com.google.firebase:firebase-measurement-connector` | 19.0.0 | Android-SDK-License |
| `com.google.firebase:firebase-messaging` | 26.0.3 | Apache-2.0 |
| `com.google.guava:listenablefuture` | 1.0 | Apache-2.0 |
| `com.squareup.okio:okio-jvm` | 3.4.0 | Apache-2.0 |
| `javax.inject:javax.inject` | 1 | Apache-2.0 |
| `org.jetbrains:annotations` | 23.0.0 | Apache-2.0 |
| `org.jetbrains.kotlin:kotlin-android-extensions-runtime` | 1.9.22 | Apache-2.0 |
| `org.jetbrains.kotlin:kotlin-parcelize-runtime` | 1.9.22 | Apache-2.0 |
| `org.jetbrains.kotlin:kotlin-stdlib` | 2.1.21 | Apache-2.0 |
| `org.jetbrains.kotlin:kotlin-stdlib-jdk7` | 2.1.21 | Apache-2.0 |
| `org.jetbrains.kotlin:kotlin-stdlib-jdk8` | 2.1.21 | Apache-2.0 |
| `org.jetbrains.kotlinx:atomicfu-jvm` | 0.17.0 | Apache-2.0 |
| `org.jetbrains.kotlinx:kotlinx-coroutines-core-jvm` | 1.10.2 | Apache-2.0 |
| `org.jetbrains.kotlinx:kotlinx-coroutines-play-services` | 1.10.2 | Apache-2.0 |
| `org.jetbrains.kotlinx:kotlinx-serialization-core-jvm` | 1.6.3 | Apache-2.0 |
| `org.jetbrains.kotlinx:kotlinx-serialization-protobuf-jvm` | 1.6.3 | Apache-2.0 |
| `androidx.datastore:datastore-preferences-core-jvm` | 1.1.7 | Apache-2.0 |
